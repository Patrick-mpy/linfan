// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;

namespace LinFan.App.Controllers;

// „Alle kalibrieren" and „Kalibrieren" for the ticked fans in Settings › Lüfter: the fan-by-fan sequence of the setup
// assistant (CalibrationSequence), over the controlled fans of the whole list, of the selection or of the fans a notice
// names. It orchestrates the existing calibrate and cancel commands only; the speed sensor is not coupled here (a hand-set
// one stays), so a fan without one is left out and named in the question. Question, progress and result are banners
// at the bulk bar.
public partial class CurveEditorController
{
    private CalibrationSequence _calibrationRun = null!;

    // Why calibrating cannot start right now (see RefreshDeviceActionsBlocked); empty when it can.
    private string _calibrationBlockedReason = "";

    // The fans of the last finished run, for the result banner (their rows tell what they can do now).
    private List<RowCalibrationFan> _resultFans = [];
    private Dictionary<string, string> _resultFailures = new(StringComparer.Ordinal);
    private bool _resultStopped;

    private void InitCalibrationRun(Func<string, Task>? calibrate, Func<Task>? cancelCalibration)
    {
        _calibrationRun = new CalibrationSequence(
            calibrate ?? (_ => Task.CompletedTask), cancelCalibration ?? (() => Task.CompletedTask));
        _calibrationRun.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(CalibrationSequence.IsRunning):
                    // The daemon is not busy between two fans - another device action must not slip in there.
                    RefreshDeviceActionsBlocked();
                    OnPropertyChanged(nameof(IsCalibratingFans));
                    OnPropertyChanged(nameof(CalibrationRunTitle));
                    StopCalibrationRunCommand.NotifyCanExecuteChanged();
                    break;
                case nameof(CalibrationSequence.IsStopping):
                    // Until the cancels are out nothing else may start on the daemon.
                    RefreshDeviceActionsBlocked();
                    OnPropertyChanged(nameof(IsCalibratingFans));
                    ConfirmCalibrationCommand.NotifyCanExecuteChanged();
                    break;
                case nameof(CalibrationSequence.FanIndex):
                case nameof(CalibrationSequence.FanCount):
                    OnPropertyChanged(nameof(CalibrationRunTitle));
                    break;
                case nameof(CalibrationSequence.Progress):
                    OnPropertyChanged(nameof(CalibrationRunText));
                    break;
                case nameof(CalibrationSequence.OverallProgress):
                    OnPropertyChanged(nameof(CalibrationRunPercent));
                    break;
            }
        };
    }

    // --- The question ---------------------------------------------------------------------------

    /// <summary>The request waiting for the user's yes (or no); null when none is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCalibrationRequest), nameof(CalibrationRequestTitle), nameof(CalibrationRequestText),
        nameof(CalibrationRequestSkipped), nameof(HasCalibrationRequestSkipped), nameof(CalibrationRequestBlocked),
        nameof(HasCalibrationRequestBlocked))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCalibrationCommand))]
    private CalibrationRequest? _calibrationRequest;

    public bool HasCalibrationRequest => CalibrationRequest is not null;

    public string CalibrationRequestTitle => CalibrationRequest is { } request
        ? request.FanIds.Count == 0 ? Localizer.Instance["FanSections.CalibrateNoFans"]
        : request.FanIds.Count == 1 ? Localizer.Instance["FanSections.CalibrateConfirmTitleOne"]
        : Localizer.Instance.Format(
            request.IncludesPump ? "FanSections.CalibrateConfirmTitlePump" : "FanSections.CalibrateConfirmTitle", request.FanIds.Count)
        : "";

    /// <summary>What happens to the fans (and pumps) - loud, takes minutes, can be cancelled.</summary>
    public string CalibrationRequestText => Localizer.Instance[
        CalibrationRequest is { IncludesPump: true } ? "FanSections.CalibrateConfirmTextPump" : "FanSections.CalibrateConfirmText"];

    /// <summary>Names the controlled fans the run leaves out, so nobody assumes everything is calibrated afterwards.</summary>
    public string CalibrationRequestSkipped => CalibrationRequest is { SkippedWithoutSpeedSensor: > 0 } request
        ? request.SkippedWithoutSpeedSensor == 1
            ? Localizer.Instance["FanSections.CalibrateSkippedOne"]
            : Localizer.Instance.Format("FanSections.CalibrateSkipped", request.SkippedWithoutSpeedSensor)
        : "";

    public bool HasCalibrationRequestSkipped => CalibrationRequestSkipped.Length > 0;

    /// <summary>Why the run cannot start now (offline, dry run, busy, unsaved pump marking); empty when it can.</summary>
    public string CalibrationRequestBlocked => CalibrationRequest is null ? "" : _calibrationBlockedReason;

    public bool HasCalibrationRequestBlocked => CalibrationRequestBlocked.Length > 0;

    // The controlled fans of a scope that can be measured, and how many controlled ones cannot (no speed sensor).
    private CalibrationRequest BuildCalibrationRequest(Func<FanAssignRow, bool> inScope)
    {
        List<FanAssignRow> controlled = Fans.Where(f => f.IsControlled && inScope(f)).ToList();
        List<FanAssignRow> measurable = controlled.Where(IsCalibratable).ToList();
        return new CalibrationRequest(
            measurable.Select(f => f.FanId).ToList(), controlled.Count - measurable.Count, measurable.Any(f => f.IsPump));
    }

    private void Ask(CalibrationRequest request)
    {
        if (IsCalibratingFans)
            return;
        ClearCalibrationResult();
        CalibrationRequest = request;
    }

    /// <summary>Opens the question for every controlled fan.</summary>
    public void RequestCalibrateAll() => Ask(BuildCalibrationRequest(_ => true));

    /// <summary>
    /// Opens the question for the named fans (those still controlled and measurable): the overview's notice about outdated
    /// calibrations (<c>Overview.HintCalibrationOutdated</c>) and the bulk bar's ticked fans. Nothing starts before the
    /// user confirms; while calibrating is locked the question says why instead.
    /// </summary>
    public void RequestCalibrate(IReadOnlyCollection<string> fanIds) =>
        Ask(BuildCalibrationRequest(f => fanIds.Contains(f.FanId)));

    [RelayCommand(CanExecute = nameof(CanCalibrateAll))]
    private void CalibrateAll() => RequestCalibrateAll();

    private bool CanCalibrateSelected() =>
        !IsCalibratingFans && _calibrationBlockedReason.Length == 0 && Fans.Any(f => f.IsSelected && IsCalibratable(f));

    /// <summary>„Kalibrieren" of the bulk bar: the ticked fans.</summary>
    [RelayCommand(CanExecute = nameof(CanCalibrateSelected))]
    private void CalibrateSelected() => Ask(BuildCalibrationRequest(f => f.IsSelected));

    public string CalibrateSelectedTooltip => _calibrationBlockedReason.Length > 0 ? _calibrationBlockedReason
        : Localizer.Instance["FanSections.CalibrateSelectedTooltip"];

    private bool CanConfirmCalibration() =>
        CalibrationRequest is { FanIds.Count: > 0 } && _calibrationBlockedReason.Length == 0 && _calibrationRun.CanStart;

    [RelayCommand(CanExecute = nameof(CanConfirmCalibration))]
    private async Task ConfirmCalibration()
    {
        if (CalibrationRequest is not { } request || !CanConfirmCalibration())
            return;
        CalibrationRequest = null;

        // The fans may have changed since the question: only those still controlled and measurable run.
        List<FanAssignRow> fans = request.FanIds
            .Select(id => Fans.FirstOrDefault(f => f.FanId == id))
            .OfType<FanAssignRow>()
            .Where(IsCalibratable)
            .ToList();
        if (fans.Count == 0)
            return;

        // Manual control left on: the service ends it when the fan's calibration starts, but a fan later in the run would
        // keep its manual value until then - let go of every one now (see FanAssignRow.StartDeviceAction).
        foreach (FanAssignRow fan in fans)
            fan.Manual.Revert();

        var run = fans.Select(f => new RowCalibrationFan(f)).ToList();
        CalibrationRunEnd end = await _calibrationRun.RunAsync(run.Cast<ICalibrationFan>().ToList());
        switch (end)
        {
            // A stopped run reports as well: what failed before the stop would otherwise never be seen.
            case CalibrationRunEnd.Finished or CalibrationRunEnd.Stopped:
                _resultStopped = end == CalibrationRunEnd.Stopped;
                _resultFans = run;
                _resultFailures = new Dictionary<string, string>(_calibrationRun.FailureReasons, StringComparer.Ordinal);
                RebuildCalibrationResult();
                break;
            case CalibrationRunEnd.Interrupted:
                Status.Set(Localizer.Instance.Format("OnboardingCtrl.CalibrationInterrupted", _calibrationRun.InterruptedMessage), isError: true);
                break;
        }
    }

    [RelayCommand]
    private void DismissCalibrationRequest() => CalibrationRequest = null;

    // --- Progress -------------------------------------------------------------------------------

    /// <summary>A calibration of several fans is running (started from here), or still sending its cancels.</summary>
    public bool IsCalibratingFans => _calibrationRun.IsRunning || _calibrationRun.IsStopping;

    public string CalibrationRunTitle => Localizer.Instance.Format(
        "OnboardingCtrl.CalibrationRunningTitle", _calibrationRun.FanIndex, _calibrationRun.FanCount);

    public string CalibrationRunText => _calibrationRun.Progress;

    public double CalibrationRunPercent => _calibrationRun.OverallProgress;

    /// <summary>„Abbrechen" of the run: stops the whole sequence, what is calibrated stays.</summary>
    [RelayCommand(CanExecute = nameof(IsCalibratingFans))]
    private Task StopCalibrationRun() => _calibrationRun.StopAsync();

    /// <summary>
    /// Ends a running calibration and sends its cancels - the window closes or goes to the tray, where nobody watches the
    /// run (the daemon would measure on, and the paused snapshots would never report a result).
    /// </summary>
    public Task CancelCalibrationRunAsync() => _calibrationRun.StopAsync();

    // A fan LinFan stops controlling while it is measured is dropped from the run, as in the assistant.
    private void DropFromCalibrationRun(FanAssignRow fan)
    {
        if (!fan.IsControlled)
            _calibrationRun.Drop(fan.FanId);
    }

    // A fan's own „Abbrechen" while the sequence runs would only skip that fan (the daemon reports it cancelled and the
    // sequence goes on): it ends the whole run instead.
    private Task CancelCalibrationOfRow() =>
        _calibrationRun.IsRunning ? _calibrationRun.StopAsync() : _cancelCalibration?.Invoke() ?? Task.CompletedTask;

    // --- The result -----------------------------------------------------------------------------

    /// <summary>The lines of the result banner after a run: how many were measured, what they can do now, what failed.</summary>
    public ObservableCollection<string> CalibrationResultLines { get; } = new();

    public bool HasCalibrationResult => CalibrationResultLines.Count > 0;

    [RelayCommand]
    private void DismissCalibrationResult() => ClearCalibrationResult();

    private void ClearCalibrationResult()
    {
        _resultFans = [];
        _resultFailures.Clear();
        _resultStopped = false;
        RebuildCalibrationResult();
    }

    // Built from the rows, so „can stop at 0 %" follows the calibration the service stores a tick after the result.
    private void RebuildCalibrationResult()
    {
        if (_resultFans.Count == 0 && CalibrationResultLines.Count == 0)
            return; // this runs every tick
        var lines = new List<string>();
        if (_resultFans.Count > 0)
        {
            List<RowCalibrationFan> measured = _resultFans.Where(f => f.CalibrationState == OnboardingCalibrationState.Done).ToList();
            string head = (_resultStopped ? "FanSections.CalibrateResultStopped" : "FanSections.CalibrateResult")
                          + (_resultFans.Any(f => f.IsPump) ? "Pump" : "");
            lines.Add(Localizer.Instance.Format(head, measured.Count, _resultFans.Count));
            if (measured.Count > 0)
            {
                int stoppable = measured.Count(f => f.Row.StopEligible);
                // The example names the silent profile; without one (or without a name) the sentence ends before it.
                string? silent = Profiles.FirstOrDefault(p => p.Id == "silent")?.Name;
                if (string.IsNullOrWhiteSpace(silent))
                    silent = null;
                lines.Add((stoppable, silent) switch
                {
                    (0, _) => Localizer.Instance["FanSections.CalibrateResultNoStop"],
                    (1, null) => Localizer.Instance["FanSections.CalibrateResultStopOneNoProfile"],
                    (_, null) => Localizer.Instance.Format("FanSections.CalibrateResultStopNoProfile", stoppable),
                    (1, _) => Localizer.Instance.Format("FanSections.CalibrateResultStopOne", silent),
                    _ => Localizer.Instance.Format("FanSections.CalibrateResultStop", stoppable, silent),
                });
            }
            foreach (RowCalibrationFan fan in _resultFans.Where(f => f.CalibrationState == OnboardingCalibrationState.Failed))
                lines.Add(Localizer.Instance.Format("FanSections.CalibrateResultFailed", fan.DisplayName,
                    _resultFailures.GetValueOrDefault(fan.FanId) is { Length: > 0 } reason ? reason : Localizer.Instance["FanSections.CalibrateFailUnknown"]));
        }
        if (lines.SequenceEqual(CalibrationResultLines))
            return;
        FilteredListView.Sync(CalibrationResultLines, lines);
        OnPropertyChanged(nameof(HasCalibrationResult));
    }

    // --- Availability ---------------------------------------------------------------------------

    // What changed last time: the notifications below only go out when it differs (this runs every tick).
    private string? _calibrationAvailability;

    private void RefreshCalibrationAvailability()
    {
        string state = _calibrationBlockedReason + "|" + Fans.Any(IsCalibratable) + "|" + Fans.Count(f => f.IsSelected && IsCalibratable(f));
        if (state != _calibrationAvailability)
        {
            _calibrationAvailability = state;
            OnPropertyChanged(nameof(CalibrateAllTooltip));
            OnPropertyChanged(nameof(CanCalibrateAll));
            OnPropertyChanged(nameof(CalibrateSelectedTooltip));
            CalibrateAllCommand.NotifyCanExecuteChanged();
            CalibrateSelectedCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CalibrationRequestBlocked));
            OnPropertyChanged(nameof(HasCalibrationRequestBlocked));
            ConfirmCalibrationCommand.NotifyCanExecuteChanged();
        }
        RebuildCalibrationResult();
    }

    /// <summary>
    /// „Alle kalibrieren" has a fan to measure and calibrating can start: locked like the rows' „Kalibrieren" (offline, dry
    /// run, busy, unsaved pump marking), with the reason as its tooltip. The overview's notice still opens the question,
    /// which names the lock.
    /// </summary>
    public bool CanCalibrateAll => !IsCalibratingFans && _calibrationBlockedReason.Length == 0 && Fans.Any(IsCalibratable);

    public string CalibrateAllTooltip => _calibrationBlockedReason.Length > 0 ? _calibrationBlockedReason
        : !Fans.Any(IsCalibratable) ? Localizer.Instance["FanSections.CalibrateNoFans"]
        : Localizer.Instance["FanSections.CalibrateAllTooltip"];

    private static bool IsCalibratable(FanAssignRow fan) => fan.IsControlled && !fan.LacksSpeedSensor;

    // The texts follow the language.
    private void NotifyCalibrationLanguageChanged()
    {
        _calibrationAvailability = null;
        RefreshCalibrationAvailability();
        OnPropertyChanged(nameof(CalibrationRequestTitle));
        OnPropertyChanged(nameof(CalibrationRequestText));
        OnPropertyChanged(nameof(CalibrationRequestSkipped));
        OnPropertyChanged(nameof(CalibrationRunTitle));
        OnPropertyChanged(nameof(CalibrateSelectedTooltip));
        CalibrationResultLines.Clear(); // rebuilt in the new language from the same rows
        RebuildCalibrationResult();
    }

    // The sequence's view of a settings row: the row mirrors the daemon's calibration itself, so the state is only kept.
    private sealed class RowCalibrationFan(FanAssignRow row) : ICalibrationFan
    {
        public FanAssignRow Row => row;
        public string FanId => row.FanId;
        public string DisplayName => row.DisplayName;
        // A marking the service does not know yet would run the pump out at PWM 0: such a fan is left out.
        public bool IsManaged => row.IsControlled && !row.PumpMarkingUnsaved;
        public bool IsPump => row.IsPump;
        public string LiveRpmText => row.LiveRpm;
        public OnboardingCalibrationState CalibrationState { get; set; }
    }
}
