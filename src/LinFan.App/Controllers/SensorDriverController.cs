// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// The card that says why the mainboard's own fans and temperatures are missing (Linux: no Super-I/O driver bound; Windows:
/// no usable PawnIO, where it only links PawnIO's site - installing a driver is the user's step) - in the
/// setup assistant's welcome page and in Settings › Diagnostics, one instance for both. Where no driver is loaded it offers
/// to load one: the daemon's own <c>load-driver</c>, run as root through polkit (<see cref="ISensorDriverLoader"/>), and the
/// same command to copy for a terminal. Where a driver is loaded but found no chip it only explains the resource conflict
/// and its risk - LinFan never works around it. The card lasts exactly as long as the daemon reports the hint: after a
/// load that bound the chip, its next rescan (within about 5 s) drops it (<see cref="ChipsFound"/> counts that).
/// The result texts say all a user needs to act; the raw output (German, the CLI's) and the exit code are details for a
/// bug report.
/// </summary>
public sealed partial class SensorDriverController : ObservableObject, IDisposable
{
    /// <summary>How long the copy button says "Copied".</summary>
    public static readonly TimeSpan CopiedFeedback = TimeSpan.FromSeconds(2);

    /// <summary>The command's own exit code for "no in-tree driver found a chip" (<c>load-driver</c>).</summary>
    internal const int ExitNoChip = 4;

    /// <summary>The command's own exit code for "the firmware claims the chip's registers" (<c>load-driver</c>).</summary>
    internal const int ExitConflict = 5;

    /// <summary>pkexec: the user dismissed the password prompt, or is not authorized.</summary>
    internal const int ExitDismissed = 126;

    /// <summary>pkexec: authentication failed, or the command could not be run.</summary>
    internal const int ExitAuthFailed = 127;

    /// <summary>
    /// Where PawnIO comes from (<see cref="SensorDriverProblem.NotInstalled"/>). A constant of the app: a page the
    /// service names over IPC is never opened.
    /// </summary>
    internal const string PawnIoUrl = "https://pawnio.eu";

    /// <summary>The driver name the Windows backend reports for PawnIO; another driver to install gets no link or text of its own.</summary>
    internal const string PawnIoDriver = "PawnIO";

    // The output shown below a result; load-driver writes a few lines, anything far beyond that is cut.
    private const int MaxOutputChars = 4000;

    private readonly ISensorDriverLoader _loader;
    private readonly UiSettingsStore? _store;
    private readonly Action<string, string, Exception>? _recordError;
    private readonly Func<string, Task<bool>> _openUrl;
    private readonly DelayedAction _copiedReset;
    private SensorDriverReading? _hint;
    private SensorDriverResult _result;
    private int? _resultExitCode;
    private string? _dismissedKey;
    private string? _gaveUpKey;
    private int? _gaveUpExitCode;

    /// <param name="store">
    /// Where a hidden hint and a load that gave up are remembered (the GUI's own settings); <c>null</c> = for this run only.
    /// </param>
    /// <param name="recordError">Where a failed copy is recorded (the GUI log); the view reports it here.</param>
    /// <param name="clock">Time source of the "Copied" feedback (tests pin it).</param>
    /// <param name="openUrl">Opens the driver's web page (tests record it); default: the browser.</param>
    public SensorDriverController(ISensorDriverLoader loader, Action<string, string, Exception>? recordError = null,
        TimeProvider? clock = null, UiSettingsStore? store = null, Func<string, Task<bool>>? openUrl = null)
    {
        _loader = loader;
        _openUrl = openUrl ?? UrlLauncher.OpenAsync;
        _store = store;
        UiSettings? settings = store?.Load();
        _dismissedKey = settings?.DismissedSensorDriverHint;
        _gaveUpKey = settings?.GaveUpSensorDriverHint;
        _gaveUpExitCode = settings?.GaveUpSensorDriverExitCode;
        _recordError = recordError;
        _copiedReset = new DelayedAction(clock);
        Status = new TransientStatus(clock: clock);
        Localizer.Instance.PropertyChanged += OnLanguageChanged;
    }

    /// <summary>The daemon reports a hint - the card shows, unless the user hid it (<see cref="ShowCard"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCard), nameof(ShowHiddenNote))]
    private bool _isVisible;

    /// <summary>The user hid this very hint ("Don't show again"); another cause or driver shows again.</summary>
    public bool IsDismissed => _hint is not null && _dismissedKey is not null && HintKey(_hint) == _dismissedKey;

    /// <summary>The card itself: a hint the user has not hidden.</summary>
    public bool ShowCard => IsVisible && !IsDismissed;

    /// <summary>In Settings › Diagnostics a hidden hint leaves a line that brings it back.</summary>
    public bool ShowHiddenNote => IsVisible && IsDismissed;

    /// <summary>
    /// "Don't show again" - for every hint, also while a load is on offer (the text says it may be skipped); not while
    /// a load runs, nor once one bound the chip (the card goes by itself then).
    /// </summary>
    public bool CanDismiss => _hint is not null && !IsRunning && !IsSuccess;

    /// <summary>
    /// The overview names the missing driver: no driver loaded, the card can load it or show the command, and the user
    /// has neither hidden the card nor seen a load give up (no chip, conflict) - there is nothing to set up then. A driver
    /// to install (Windows) counts until the user hides the card.
    /// </summary>
    public bool NeedsSetup => !IsDismissed
        && ((Problem == SensorDriverProblem.NotLoaded && Command is not null && !GaveUp) || NeedsInstall);

    /// <summary>The driver has to be installed by the user (Windows: PawnIO): the card links its site.</summary>
    public bool NeedsInstall => IsPawnIoMissing(_hint);

    /// <summary>The hint is PawnIO missing - the one driver to install this GUI knows (text, link, overview line).</summary>
    internal static bool IsPawnIoMissing(SensorDriverReading? hint) =>
        hint is { Problem: SensorDriverProblem.NotInstalled, Driver: PawnIoDriver };

    /// <summary>"Notice hidden" with "Undo", in the main window's toasts.</summary>
    public TransientStatus Status { get; }

    /// <summary>The load runs (the password prompt included).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLoadButton), nameof(ShowRetryButton), nameof(ShowResult), nameof(ShowCommandDirect),
        nameof(ShowCommandBehindExpander), nameof(CanDismiss))]
    [NotifyCanExecuteChangedFor(nameof(LoadCommand), nameof(DismissCommand))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyLabel))]
    private bool _isCopied;

    /// <summary>What is missing; <c>null</c> = no hint, or a cause this GUI does not know.</summary>
    public SensorDriverProblem? Problem => _hint?.Problem;

    public string Title => Localizer.Instance["SensorDriver.Title"];

    /// <summary>The explanation for the reported cause.</summary>
    public string Text => _hint switch
    {
        null => "",
        { Problem: SensorDriverProblem.NotLoaded } => Localizer.Instance["SensorDriver.NotLoadedText"],
        { Problem: SensorDriverProblem.LoadedWithoutChip } => Localizer.Instance["SensorDriver.WithoutChipText"],
        { Problem: SensorDriverProblem.NotInstalled, Driver: PawnIoDriver } => Localizer.Instance["SensorDriver.NotInstalledText"],
        _ => Localizer.Instance["SensorDriver.UnknownText"],
    };

    /// <summary>
    /// The explanation stays until a load ended without a way forward (no chip, conflict): then the result says it all,
    /// and the offer it made would only repeat.
    /// </summary>
    public bool ShowText => !GaveUp;

    /// <summary>The driver behind a conflict, for those who want it - the text itself names none.</summary>
    public string? TextTooltip => Problem == SensorDriverProblem.LoadedWithoutChip && _hint?.Driver is { Length: > 0 } driver
        ? Localizer.Instance.Format("SensorDriver.DriverTooltip", driver)
        : null;

    /// <summary>The risk of the way around a resource conflict - LinFan names it, never takes it.</summary>
    public string RiskText => Problem == SensorDriverProblem.LoadedWithoutChip ? Localizer.Instance["SensorDriver.WithoutChipRisk"] : "";

    public bool HasRiskText => RiskText.Length > 0;

    /// <summary>The way around, by name - only in the tooltip.</summary>
    public string RiskTooltip => Localizer.Instance["SensorDriver.WithoutChipRiskTooltip"];

    // A load ended in a state another try would not change: no matching driver, or the firmware keeps the chip.
    private bool GaveUp => _result is SensorDriverResult.NoChip or SensorDriverResult.Conflict;

    /// <summary>The card asks for something to do (load the driver, or try again after a failure): the warning style.</summary>
    public bool IsWarning => (Problem == SensorDriverProblem.NotLoaded && !GaveUp && _result != SensorDriverResult.Loaded)
        || NeedsInstall;

    /// <summary>The driver was loaded: the success mark.</summary>
    public bool IsSuccess => _result == SensorDriverResult.Loaded;

    /// <summary>Nothing to do here (a conflict, an unknown cause, a load that found nothing): the info style.</summary>
    public bool IsInfo => !IsWarning && !IsSuccess;

    /// <summary>
    /// How many times a load bound the chip and the daemon then dropped the hint - the setup assistant compares it with the
    /// count at its start to say the fans were found after the card is gone.
    /// </summary>
    public int ChipsFound { get; private set; }

    /// <summary>
    /// The command, as sent, when it is the installed daemon's (<see cref="SensorDriverCommand.IsAllowed"/>); <c>null</c>
    /// otherwise - neither the button nor the terminal command then: both end in a root prompt.
    /// </summary>
    private IReadOnlyList<string>? Command =>
        _hint is { Problem: SensorDriverProblem.NotLoaded, LoadCommand: { } command } && SensorDriverCommand.IsAllowed(command)
            ? command
            : null;

    // A command to run, polkit's pkexec to run it with, and nothing running yet.
    private bool CanOffer => Command is not null && _loader.IsAvailable && !IsRunning;

    /// <summary>"Load driver", the card's main action - until a load ended without a way forward.</summary>
    public bool ShowLoadButton => CanOffer && !GaveUp;

    /// <summary>"Try again", a secondary action, after a load that found no chip or ran into the conflict.</summary>
    public bool ShowRetryButton => CanOffer && GaveUp;

    /// <summary>The same command for a terminal - also where the button is not offered (no pkexec).</summary>
    public string ManualCommand => Command is { } command ? SensorDriverCommand.ForTerminal(command) : "";

    public bool HasManualCommand => ManualCommand.Length > 0;

    // Where the password prompt cannot be had - no pkexec, or it did not start - the terminal is the way, shown directly.
    private bool NoPrompt => !_loader.IsAvailable || (_result == SensorDriverResult.Failed && _resultExitCode is null);

    /// <summary>The terminal command in the open: no password prompt to offer.</summary>
    public bool ShowCommandDirect => HasManualCommand && !GaveUp && !IsRunning && NoPrompt;

    /// <summary>The terminal command behind a collapsed "Use a terminal instead", next to the button.</summary>
    public bool ShowCommandBehindExpander => HasManualCommand && !GaveUp && !IsRunning && !NoPrompt;

    public string CopyLabel => Localizer.Instance[IsCopied ? "OfflineBanner.Copied" : "OfflineBanner.Copy"];

    public string RunningText => Localizer.Instance["SensorDriver.Running"];

    /// <summary>The outcome of the last load, until the hint goes away; empty before one.</summary>
    public string ResultText => _result switch
    {
        SensorDriverResult.Loaded => Localizer.Instance["SensorDriver.ResultLoaded"],
        SensorDriverResult.NoChip => Localizer.Instance["SensorDriver.ResultNoChip"],
        SensorDriverResult.Conflict => Localizer.Instance["SensorDriver.ResultConflict"],
        SensorDriverResult.Dismissed => Localizer.Instance["SensorDriver.ResultDismissed"],
        SensorDriverResult.AuthFailed => Localizer.Instance["SensorDriver.ResultAuthFailed"],
        SensorDriverResult.Failed => Localizer.Instance[
            _resultExitCode is null ? "SensorDriver.ResultNotStarted" : "SensorDriver.ResultFailed"],
        _ => "",
    };

    public bool ShowResult => _result != SensorDriverResult.None && !IsRunning;

    /// <summary>The result is a failure (not a success, nor a dismissed prompt).</summary>
    public bool ResultFailed => _result is SensorDriverResult.NoChip or SensorDriverResult.Conflict or SensorDriverResult.AuthFailed
        or SensorDriverResult.Failed;

    /// <summary>
    /// What the command wrote, with its exit code - behind the collapsed "Details" (no chip: the out-of-tree drivers it
    /// names; a failure: what to report).
    /// </summary>
    public string ResultOutput => _result switch
    {
        SensorDriverResult.None or SensorDriverResult.Loaded or SensorDriverResult.Dismissed => "",
        _ when _resultExitCode is { } code =>
            string.Join('\n', new[] { Localizer.Instance.Format("SensorDriver.ExitCode", code), _resultOutput }.Where(l => l.Length > 0)),
        _ => _resultOutput,
    };

    public bool HasResultOutput => ResultOutput.Length > 0;

    private string _resultOutput = "";

    /// <summary>The last reported outcome, for tests.</summary>
    internal SensorDriverResult Result => _result;

    /// <summary>Takes the daemon's hint from each snapshot; without one (gone, offline) the card hides and forgets its result.</summary>
    public void Apply(MonitorSnapshot snapshot)
    {
        SensorDriverReading? hint = snapshot.Connected ? snapshot.SensorDriver : null;
        if (hint is null ? _hint is null : _hint is not null && SameHint(hint, _hint))
            return;
        SensorDriverReading? previous = _hint;
        _hint = hint;
        IsVisible = hint is not null;
        if (hint is null)
        {
            if (_result == SensorDriverResult.Loaded && snapshot.Connected)
                ChipsFound++;
            if (snapshot.Connected)
                RememberGaveUp(null, null); // the daemon reports nothing missing - offline says nothing about it
            SetResult(SensorDriverResult.None, null, "");
        }
        else if (_gaveUpKey == HintKey(hint))
        {
            // A load that gave up on this very hint, in an earlier run or before the service went offline: the info state.
            // Its output is not kept - "Details" would hold only the exit code. Already showing it (only the command
            // changed), the card keeps its own result and output.
            if (!GaveUp && !IsRunning)
                SetResult(_gaveUpExitCode == ExitConflict ? SensorDriverResult.Conflict : SensorDriverResult.NoChip, null, "");
        }
        else
        {
            if (_gaveUpKey is not null)
                RememberGaveUp(null, null); // another hint: what gave up before says nothing about it
            if (previous is not null && HintKey(previous) != HintKey(hint) && !IsRunning)
                SetResult(SensorDriverResult.None, null, ""); // nor does the result of a load for the hint before
        }
        NotifyHint();
    }

    // The record compares the command list by reference, and each snapshot brings a new list.
    private static bool SameHint(SensorDriverReading a, SensorDriverReading b) =>
        a.Problem == b.Problem && a.Driver == b.Driver
        && (a.LoadCommand is null ? b.LoadCommand is null : b.LoadCommand is not null && a.LoadCommand.SequenceEqual(b.LoadCommand));

    private bool CanLoad() => CanOffer;

    /// <summary>Runs the command as root through polkit and reports how it ended.</summary>
    [RelayCommand(CanExecute = nameof(CanLoad))]
    private async Task Load()
    {
        if (Command is not { } command || IsRunning)
            return;
        IsRunning = true;
        SetResult(SensorDriverResult.None, null, "");
        SensorDriverLoadResult outcome;
        try
        {
            outcome = await _loader.LoadAsync(command);
        }
        catch (Exception ex)
        {
            outcome = new SensorDriverLoadResult(null, "", ex.Message);
        }
        finally
        {
            IsRunning = false;
        }
        if (_hint is null)
            return; // the hint went meanwhile (the chip appeared, or the service went offline) - and the card with it
        RememberGaveUp(outcome.ExitCode is ExitNoChip or ExitConflict ? HintKey(_hint) : null,
            outcome.ExitCode is ExitNoChip or ExitConflict ? outcome.ExitCode : null);
        switch (outcome.ExitCode)
        {
            case 0:
                SetResult(SensorDriverResult.Loaded, 0, "");
                break;
            case ExitNoChip:
                // What each driver said, then the out-of-tree drivers it names.
                SetResult(SensorDriverResult.NoChip, ExitNoChip, Shown(outcome.Output, outcome.Error));
                break;
            case ExitConflict:
                SetResult(SensorDriverResult.Conflict, ExitConflict, Shown(outcome.Output));
                break;
            case ExitDismissed:
                SetResult(SensorDriverResult.Dismissed, ExitDismissed, "");
                break;
            case ExitAuthFailed:
                SetResult(SensorDriverResult.AuthFailed, ExitAuthFailed, Shown(outcome.Output, outcome.Error));
                break;
            default:
                SetResult(SensorDriverResult.Failed, outcome.ExitCode, Shown(outcome.Output, outcome.Error));
                break;
        }
    }

    /// <summary>Opens the driver's site in the browser (best effort: the text names it too).</summary>
    [RelayCommand]
    private async Task OpenDriverPage()
    {
        if (NeedsInstall)
            await _openUrl(PawnIoUrl);
    }

    /// <summary>Hides this hint for good (until another one comes) - in the GUI's own settings, not the daemon's config.</summary>
    [RelayCommand(CanExecute = nameof(CanDismiss))]
    private void Dismiss()
    {
        if (_hint is null || !CanDismiss)
            return;
        SetDismissed(HintKey(_hint));
        Status.SetWithAction(Localizer.Instance["SensorDriver.HiddenToast"], Localizer.Instance["CurveEditorCtrl.UndoAction"],
            ShowAgainCommand);
    }

    /// <summary>Brings a hidden hint back (Settings › Diagnostics, or the toast's "Undo").</summary>
    [RelayCommand]
    private void ShowAgain()
    {
        SetDismissed(null);
        Status.Set("");
    }

    private void SetDismissed(string? key)
    {
        _dismissedKey = key;
        _store?.Update(s => s with { DismissedSensorDriverHint = key });
        NotifyDismissed();
    }

    // A load that gave up (no chip, conflict) is remembered with its hint, so the next start does not offer it as new.
    private void RememberGaveUp(string? key, int? exitCode)
    {
        if (_gaveUpKey == key && _gaveUpExitCode == exitCode)
            return;
        _gaveUpKey = key;
        _gaveUpExitCode = exitCode;
        _store?.Update(s => s with { GaveUpSensorDriverHint = key, GaveUpSensorDriverExitCode = exitCode });
    }

    /// <summary>
    /// What identifies a hint for "Don't show again" and a load that gave up: its cause and the driver it names. Only
    /// <see cref="SensorDriverProblem.LoadedWithoutChip"/> and <see cref="SensorDriverProblem.NotInstalled"/> name a
    /// driver - every <see cref="SensorDriverProblem.NotLoaded"/>
    /// hint has the same key, whichever driver the load would find.
    /// </summary>
    internal static string HintKey(SensorDriverReading hint) => $"{hint.Problem}|{hint.Driver}";

    private void NotifyDismissed()
    {
        OnPropertyChanged(nameof(IsDismissed));
        OnPropertyChanged(nameof(ShowCard));
        OnPropertyChanged(nameof(ShowHiddenNote));
        OnPropertyChanged(nameof(NeedsSetup));
    }

    /// <summary>The view copied <see cref="ManualCommand"/>: "Copied" for <see cref="CopiedFeedback"/>.</summary>
    public void MarkCopied()
    {
        IsCopied = true;
        _copiedReset.Schedule(CopiedFeedback, () => IsCopied = false);
    }

    /// <summary>The view could not copy (a platform service failing): recorded, nothing claims success.</summary>
    public void CopyFailed(Exception exception) =>
        _recordError?.Invoke("Clipboard", "Copying the driver command failed", exception);

    // Output of a root process for display: line by line without unsafe characters, cut to a sane length.
    private static string Shown(params string[] streams)
    {
        IEnumerable<string> lines = streams
            .SelectMany(s => s.Split('\n'))
            .Select(l => UntrustedText.Strip(l.TrimEnd('\r')).TrimEnd())
            .Where(l => l.Length > 0);
        return UntrustedText.Cap(string.Join('\n', lines), MaxOutputChars);
    }

    private void SetResult(SensorDriverResult result, int? exitCode, string output)
    {
        _result = result;
        _resultExitCode = exitCode;
        _resultOutput = output;
        OnPropertyChanged(nameof(ResultText));
        OnPropertyChanged(nameof(ShowResult));
        OnPropertyChanged(nameof(ResultFailed));
        OnPropertyChanged(nameof(ResultOutput));
        OnPropertyChanged(nameof(HasResultOutput));
        NotifyState();
    }

    private void NotifyHint()
    {
        OnPropertyChanged(nameof(Problem));
        OnPropertyChanged(nameof(NeedsInstall));
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(TextTooltip));
        OnPropertyChanged(nameof(RiskText));
        OnPropertyChanged(nameof(HasRiskText));
        OnPropertyChanged(nameof(ManualCommand));
        OnPropertyChanged(nameof(HasManualCommand));
        NotifyDismissed();
        NotifyState();
    }

    // What depends on both the hint and the result.
    private void NotifyState()
    {
        OnPropertyChanged(nameof(ShowText));
        OnPropertyChanged(nameof(ShowLoadButton));
        OnPropertyChanged(nameof(ShowRetryButton));
        OnPropertyChanged(nameof(ShowCommandDirect));
        OnPropertyChanged(nameof(ShowCommandBehindExpander));
        OnPropertyChanged(nameof(IsWarning));
        OnPropertyChanged(nameof(IsSuccess));
        OnPropertyChanged(nameof(IsInfo));
        OnPropertyChanged(nameof(CanDismiss));
        OnPropertyChanged(nameof(NeedsSetup));
        LoadCommand.NotifyCanExecuteChanged();
        DismissCommand.NotifyCanExecuteChanged();
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(TextTooltip));
        OnPropertyChanged(nameof(RiskText));
        OnPropertyChanged(nameof(RiskTooltip));
        OnPropertyChanged(nameof(CopyLabel));
        OnPropertyChanged(nameof(RunningText));
        OnPropertyChanged(nameof(ResultText));
        OnPropertyChanged(nameof(ResultOutput));
    }

    public void Dispose()
    {
        Localizer.Instance.PropertyChanged -= OnLanguageChanged;
        _copiedReset.Cancel();
    }
}
