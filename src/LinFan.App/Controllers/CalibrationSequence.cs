// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;

namespace LinFan.App.Controllers;

/// <summary>
/// Calibrates several fans one after the other through the daemon's IPC commands: optionally couples a fan's speed
/// sensor first, then measures its start point, and waits for each result in the snapshots passed to
/// <see cref="Apply"/>. Shared by the assistant and the settings; it owns the cancel handshake, so no fan stays
/// measured after a stop, an error or a timeout.
/// </summary>
public sealed partial class CalibrationSequence : ObservableObject
{
    /// <summary>How long one fan's calibration may take before it is given up on and cancelled.</summary>
    internal static readonly TimeSpan CalibrationTimeout =
        CalibrationService.LongestRun(new CalibrationOptions()) + TimeSpan.FromMinutes(1);

    private readonly Func<string, Task> _sendStartCalibration;
    private readonly Func<Task> _sendCancelCalibration;
    // Optional coupling of the speed sensor before the calibration: without it each fan is calibrated at once.
    private readonly Func<string, Task>? _sendStartTachMapping;
    private readonly Func<Task>? _sendCancelTachMapping;
    private readonly TimeSpan _calibrationTimeout;

    private MonitorSnapshot? _snapshot;
    private List<ICalibrationFan> _fans = [];
    private CancellationTokenSource? _runCts;
    // Cancelled when the fan being measured is switched to hardware auto: the sequence drops it and goes on.
    private CancellationTokenSource? _fanCts;
    private TaskCompletionSource<bool>? _calibrationDoneTcs;
    private string? _waitingForFanId;
    private TaskCompletionSource<bool>? _tachMappingDoneTcs;
    private string? _waitingTachForFanId;
    private TachMappingStatus? _tachResult;
    // The previous run of the same fan may still stand in the snapshot as done or failed: it must not end the new one.
    private CalibrationStatus? _staleTerminal;
    private bool _sawRunning;
    private DateTime _staleUntil;
    private readonly TimeSpan _staleGrace;
    private TaskCompletionSource? _stopDone;

    public CalibrationSequence(Func<string, Task> sendStartCalibration, Func<Task> sendCancelCalibration,
                               Func<string, Task>? sendStartTachMapping = null, Func<Task>? sendCancelTachMapping = null,
                               TimeSpan? calibrationTimeout = null, TimeSpan? staleStatusGrace = null)
    {
        _staleGrace = staleStatusGrace ?? TimeSpan.FromSeconds(3);
        _calibrationTimeout = calibrationTimeout ?? CalibrationTimeout;
        _sendStartCalibration = sendStartCalibration;
        _sendCancelCalibration = sendCancelCalibration;
        _sendStartTachMapping = sendStartTachMapping;
        _sendCancelTachMapping = sendCancelTachMapping;
    }

    [ObservableProperty] private bool _isRunning;

    /// <summary>„Abbrechen" still sends its cancels: a run started meanwhile would get them (and lose track of its own).</summary>
    [ObservableProperty] private bool _isStopping;

    /// <summary>The fan being measured; null between runs.</summary>
    [ObservableProperty] private ICalibrationFan? _currentFan;

    /// <summary>The running phase ("Measuring at 47 % power, 830 RPM") or the last event of the run.</summary>
    [ObservableProperty] private string _progress = "";

    /// <summary>Position of the fan being measured (1-based; 0 = none yet).</summary>
    [ObservableProperty] private int _fanIndex;

    [ObservableProperty] private int _fanCount;

    /// <summary>Overall progress 0..100: the fans done plus the share of the current one.</summary>
    [ObservableProperty] private double _overallProgress;

    /// <summary>The fans of the running (or last) run, in their order.</summary>
    public IReadOnlyList<ICalibrationFan> Fans => _fans;

    /// <summary>Why a fan of the last run could not be measured (fan id → reason text), for the host's summary.</summary>
    public IReadOnlyDictionary<string, string> FailureReasons => _failures;

    private readonly Dictionary<string, string> _failures = new(StringComparer.Ordinal);

    /// <summary>The exception text of a run that ended <see cref="CalibrationRunEnd.Interrupted"/>.</summary>
    public string InterruptedMessage { get; private set; } = "";

    /// <summary>A new run may start: none runs and no stop is still sending its cancels.</summary>
    public bool CanStart => !IsRunning && !IsStopping;

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(CanStart));

    partial void OnIsStoppingChanged(bool value) => OnPropertyChanged(nameof(CanStart));

    /// <summary>
    /// Runs the sequence over <paramref name="fans"/>; the others keep the state they have. Returns at once
    /// (<see cref="CalibrationRunEnd.Stopped"/>) when a run is going or nothing is to do.
    /// </summary>
    public async Task<CalibrationRunEnd> RunAsync(IReadOnlyList<ICalibrationFan> fans)
    {
        if (!CanStart || fans.Count == 0)
            return CalibrationRunEnd.Stopped;

        IsRunning = true;
        _fans = fans.ToList();
        InterruptedMessage = "";
        _failures.Clear();
        var cts = new CancellationTokenSource();
        _runCts = cts;
        CancellationToken ct = cts.Token;

        int total = _fans.Count;
        FanCount = total;
        OverallProgress = 0;
        Progress = "";
        foreach (ICalibrationFan f in _fans)
            f.CalibrationState = OnboardingCalibrationState.Pending;

        CalibrationRunEnd end = CalibrationRunEnd.Finished;
        try
        {
            for (int i = 0; i < total; i++)
            {
                if (ct.IsCancellationRequested)
                    break;

                ICalibrationFan fan = _fans[i];
                FanIndex = i + 1;
                if (!fan.IsManaged)
                {
                    AdvanceOverall();
                    continue;
                }
                Progress = "";
                CurrentFan = fan;

                _fanCts?.Dispose();
                _fanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                CancellationToken fanToken = _fanCts.Token;

                // Phase 1: couple the speed sensor (the calibration needs it). Without the coupling path, calibrate at
                // once. No sensor / not unique / error → skip this fan's calibration, next fan.
                if (_sendStartTachMapping is not null)
                {
                    bool proceed = await CoupleFanAsync(fan, ct, fanToken);
                    if (ct.IsCancellationRequested)
                        break;
                    if (!proceed)
                    {
                        // A coupling cancelled on a timeout or a dropped fan still unwinds; at once when the daemon is idle.
                        await WaitForDaemonIdleAsync(ct);
                        continue;
                    }
                }

                // Switched to hardware auto while the coupling was acknowledged: no calibration for it.
                if (fanToken.IsCancellationRequested)
                {
                    fan.CalibrationState = OnboardingCalibrationState.Pending;
                    AdvanceOverall();
                    continue;
                }

                // Phase 2: calibrate (uses the just-coupled speed sensor - on the daemon side via RpmSource).
                fan.CalibrationState = OnboardingCalibrationState.Running;
                Progress = Localizer.Instance.Format("OnboardingCtrl.CalibrationStarting", fan.DisplayName);

                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _calibrationDoneTcs = done;
                _staleTerminal = _snapshot?.Calibration is { } last && last.FanId == fan.FanId && (last.Done || last.FailReason is not null)
                    ? last : null;
                _sawRunning = false;
                _staleUntil = DateTime.UtcNow + _staleGrace;
                _waitingForFanId = fan.FanId;

                await _sendStartCalibration(fan.FanId);

                // Wait until done - with a defensive timeout: the longest the daemon's run can take with its options,
                // plus a minute for the reads and the daemon's tick.
                using var timeoutCts = new CancellationTokenSource(_calibrationTimeout);
                using var combined = CancellationTokenSource.CreateLinkedTokenSource(fanToken, timeoutCts.Token);
                combined.Token.Register(() => done.TrySetResult(false));

                bool finished = await done.Task;
                _waitingForFanId = null;

                if (ct.IsCancellationRequested)
                    break;

                if (fanToken.IsCancellationRequested)
                {
                    // Switched to hardware auto while measured: stop its calibration, it is no longer LinFan's.
                    fan.CalibrationState = OnboardingCalibrationState.Pending;
                    await _sendCancelCalibration();
                    AdvanceOverall();
                    await WaitForDaemonIdleAsync(ct);
                    continue;
                }

                if (!finished)
                {
                    // Timeout: the daemon reported neither Done nor an error. Cancel the run and wait for it to unwind,
                    // or the daemon refuses the next start (one device action at a time) and the next fan is skipped.
                    Progress = Localizer.Instance.Format("OnboardingCtrl.CalibrationTimeout", fan.DisplayName);
                    fan.CalibrationState = OnboardingCalibrationState.Failed;
                    _failures[fan.FanId] = Localizer.Instance["FanSections.CalibrateFailTimeout"];
                    AdvanceOverall();
                    await _sendCancelCalibration();
                    await WaitForDaemonIdleAsync(ct);
                }
            }
            if (ct.IsCancellationRequested)
                end = CalibrationRunEnd.Stopped;
        }
        catch (Exception ex)
        {
            InterruptedMessage = ex.Message;
            end = CalibrationRunEnd.Interrupted;
            // Whatever the daemon still measures must not run on unattended.
            await TryCancelAsync();
        }
        finally
        {
            // Only this run's own: a run started after it (once the stop finished) keeps its sources.
            if (ReferenceEquals(_runCts, cts))
            {
                _runCts = null;
                _fanCts?.Dispose();
                _fanCts = null;
            }
            cts.Dispose();
            _waitingForFanId = null;
            _waitingTachForFanId = null;
            // A run that ended on an error leaves no fan shown as being measured.
            foreach (ICalibrationFan fan in _fans)
                if (fan.CalibrationState is OnboardingCalibrationState.Coupling or OnboardingCalibrationState.Running)
                    fan.CalibrationState = OnboardingCalibrationState.Pending;
            try
            {
                CurrentFan = null;
            }
            finally
            {
                IsRunning = false; // whatever a handler does, the run must not stay wedged
            }
        }
        return end;
    }

    /// <summary>„Abbrechen": stops the run; what is calibrated stays. No new run starts until the cancels are out.</summary>
    public async Task StopAsync()
    {
        // A second stop (the button and a fan's own cancel) waits for the first: its cancels must be out before any new run.
        if (_stopDone is { } pending)
        {
            await pending.Task;
            return;
        }
        if (!IsRunning)
            return;
        var done = _stopDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The run's finally ends it (IsRunning); until the cancels are out no new one may start.
        IsStopping = true;
        try
        {
            _runCts?.Cancel();
            _calibrationDoneTcs?.TrySetResult(false);
            _tachMappingDoneTcs?.TrySetResult(false); // a coupling phase still running is released as well
            await _sendCancelCalibration();
            if (_sendCancelTachMapping is not null)
                await _sendCancelTachMapping();
            foreach (ICalibrationFan fan in _fans)
                if (fan.CalibrationState is OnboardingCalibrationState.Coupling or OnboardingCalibrationState.Running)
                    fan.CalibrationState = OnboardingCalibrationState.Pending;
            Progress = "";
        }
        finally
        {
            IsStopping = false;
            _stopDone = null;
            done.TrySetResult();
        }
    }

    /// <summary>A fan switched to hardware auto while the run measures it: drop it (the loop sends the cancel).</summary>
    public void Drop(string fanId)
    {
        if (CurrentFan?.FanId == fanId)
            _fanCts?.Cancel();
    }

    /// <summary>
    /// Takes the daemon's snapshot (once per tick): the current fan's coupling and calibration progress, and the
    /// result the run waits for.
    /// </summary>
    public void Apply(MonitorSnapshot snapshot)
    {
        _snapshot = snapshot;
        // The daemon clears its status when a run starts: once a tick differs, the old one is gone and a status equal to it is new.
        if (_staleTerminal is not null && !Equals(snapshot.Calibration, _staleTerminal))
            _staleTerminal = null;

        // The coupling phase (runs before the calibration; never both at once).
        if (_waitingTachForFanId is { } tachFanId && snapshot.TachMapping is { } tm && tm.FanId == tachFanId)
        {
            ICalibrationFan? row = _fans.FirstOrDefault(f => f.FanId == tachFanId);
            if (!tm.Running)
            {
                // Done (Matched/NoResponse/Ambiguous/Failed): keep the result; the run decides (go on vs. skip) and picks
                // the state and text once its wait wakes.
                _tachResult = tm;
                _tachMappingDoneTcs?.TrySetResult(true);
            }
            else if (row is not null)
            {
                row.CalibrationState = OnboardingCalibrationState.Coupling;
                Progress = Localizer.Instance.Format("OnboardingCtrl.CouplingPhase", row.LiveRpmText);
            }
        }

        // The calibration's progress.
        if (_waitingForFanId is not { } fanId || snapshot.Calibration is not { } cal || cal.FanId != fanId)
            return;

        ICalibrationFan? fanRow = _fans.FirstOrDefault(f => f.FanId == fanId);
        string fanName = fanRow?.DisplayName ?? fanId;
        bool terminal = cal.Done || cal.FailReason is not null;
        // A fast refusal can equal the old status without a tick in between: after the grace period it counts as new.
        if (terminal && (_sawRunning || !Equals(cal, _staleTerminal) || DateTime.UtcNow >= _staleUntil))
        {
            if (cal.FailReason is { } reason)
            {
                string reasonText = IpcStatusText.Fail(reason, cal.OverTempC, cal.OverLimitC, cal.Pump);
                _failures[fanId] = reasonText;
                Progress = Localizer.Instance.Format("OnboardingCtrl.CalibrationError", fanName, reasonText);
                if (fanRow is not null) fanRow.CalibrationState = OnboardingCalibrationState.Failed;
            }
            else
            {
                Progress = cal.StartPwm is { } start
                    ? Localizer.Instance.Format("OnboardingCtrl.CalibrationDone", fanName, PwmScale.ToPercent((byte)Math.Clamp(start, 0, 255)))
                    : Localizer.Instance.Format("OnboardingCtrl.CalibrationDoneNoStart", fanName);
                if (fanRow is not null) fanRow.CalibrationState = OnboardingCalibrationState.Done;
            }

            // Count the current fan as done.
            if (FanCount > 0)
                OverallProgress = (double)FanIndex / FanCount * 100;

            // Wake the run so it goes on.
            _calibrationDoneTcs?.TrySetResult(true);
        }
        else if (cal.Running)
        {
            _sawRunning = true;
            if (fanRow is not null) fanRow.CalibrationState = OnboardingCalibrationState.Running;

            // The ramp's share done for the current fan (a pump's ramp walks down, as the service marks it - not a settings
            // row's unsaved draft); the overall progress adds the fans done before it.
            double fraction = CalibrationRamp.Fraction(cal.Phase, cal.CurrentPwm, cal.Pump);
            if (FanCount > 0)
                OverallProgress = (FanIndex - 1 + fraction) / FanCount * 100;

            // The phase text already carries the power ("Measuring at 47 % power").
            Progress = cal.SearchingStart
                ? IpcStatusText.SearchingStart
                : Localizer.Instance.Format("OnboardingCtrl.CalibrationPhase", IpcStatusText.Phase(cal.Phase, cal.CurrentPwm), cal.CurrentRpm);
        }
    }

    /// <summary>
    /// Couples a fan's speed sensor (phase 1, before the calibration) with the same wait pattern as the calibration
    /// (TCS + 60 s timeout). <c>true</c> when the calibration can follow; <c>false</c> on no sensor / not unique / error /
    /// timeout / dropped - the fan is marked accordingly and its calibration skipped.
    /// </summary>
    private async Task<bool> CoupleFanAsync(ICalibrationFan fan, CancellationToken ct,
                                            CancellationToken fanToken)
    {
        fan.CalibrationState = OnboardingCalibrationState.Coupling;
        Progress = Localizer.Instance.Format("OnboardingCtrl.CouplingStarting", fan.DisplayName);

        _tachResult = null;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tachMappingDoneTcs = done;
        _waitingTachForFanId = fan.FanId;

        await _sendStartTachMapping!(fan.FanId);

        using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
        using (var combined = CancellationTokenSource.CreateLinkedTokenSource(fanToken, timeoutCts.Token))
        {
            combined.Token.Register(() => done.TrySetResult(false));
            bool signaled = await done.Task;
            _waitingTachForFanId = null;

            if (ct.IsCancellationRequested)
                return false;

            if (fanToken.IsCancellationRequested)
            {
                // Switched to hardware auto while coupled: free the coordinator, the fan is no longer LinFan's.
                fan.CalibrationState = OnboardingCalibrationState.Pending;
                AdvanceOverall();
                await AckTachMapping();
                return false;
            }

            if (!signaled)
            {
                // Timeout: cancel the running coupling so the coordinator is free for the next fan.
                Progress = Localizer.Instance.Format("OnboardingCtrl.CouplingTimeout", fan.DisplayName);
                fan.CalibrationState = OnboardingCalibrationState.Failed;
                AdvanceOverall();
                await AckTachMapping();
                return false;
            }
        }

        TachMappingStatus? result = _tachResult;
        TachMappingPhase? phase = result?.Phase;

        if (phase == TachMappingPhase.Matched)
            return true; // on to the calibration - the daemon persists the assignment itself

        // Not uniquely coupled (no signal / ambiguous - e.g. two tach channels for one fan that rise together). If the
        // fan turns measurably, a usable sensor already exists (backend heuristic or an earlier assignment, which the
        // daemon leaves alone on a non-unique result): calibrate with it instead of skipping - the coupling should
        // improve a working pairing, not discard it. Only a fan without any live speed is skipped.
        if ((phase is TachMappingPhase.NoResponse or TachMappingPhase.Ambiguous) && FanHasLiveTacho(fan.FanId))
        {
            await AckTachMapping(); // acknowledge → coordinator free, then calibrate with the existing sensor
            return true;
        }

        switch (phase)
        {
            case TachMappingPhase.NoResponse:
                fan.CalibrationState = OnboardingCalibrationState.NoTacho;
                Progress = Localizer.Instance.Format("OnboardingCtrl.CouplingNoTacho", fan.DisplayName);
                break;

            case TachMappingPhase.Ambiguous:
                fan.CalibrationState = OnboardingCalibrationState.Ambiguous;
                Progress = Localizer.Instance.Format("OnboardingCtrl.CouplingAmbiguous", fan.DisplayName);
                break;

            default: // Failed (over temperature / no watchdog / unknown) or unexpectedly null
                fan.CalibrationState = OnboardingCalibrationState.Failed;
                string reason = result?.FailReason is { } r
                    ? IpcStatusText.Fail(r, result.OverTempC, result.OverLimitC)
                    : "";
                Progress = Localizer.Instance.Format("OnboardingCtrl.CouplingFailed", fan.DisplayName, reason);
                break;
        }

        AdvanceOverall();       // count the skipped fan in the overall progress (the bar does not stall)
        await AckTachMapping();  // acknowledge the final status → coordinator free for the next fan
        return false;
    }

    private void AdvanceOverall()
    {
        if (FanCount > 0)
            OverallProgress = (double)FanIndex / FanCount * 100;
    }

    /// <summary>Acknowledges a coupling's final status in the daemon (best effort; a no-op without the path).</summary>
    private Task AckTachMapping() => _sendCancelTachMapping?.Invoke() ?? Task.CompletedTask;

    // Does the fan turn measurably (positive live speed)? Then a usable speed sensor exists. FanReading.Rpm is null
    // without a readable sensor.
    private bool FanHasLiveTacho(string fanId) =>
        _snapshot?.Fans.FirstOrDefault(f => f.Id == fanId)?.Rpm is { } rpm && rpm > 0;

    /// <summary>
    /// After a fan was dropped mid-run the daemon still unwinds its calibration or coupling and would refuse the next
    /// start (silently, or as busy): wait until it reports no device action, at most 10 s.
    /// </summary>
    private async Task WaitForDaemonIdleAsync(CancellationToken ct)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(10);
        while (!ct.IsCancellationRequested && DateTime.UtcNow < until
               && _snapshot is { } snapshot && DeviceActionBlock.Busy(snapshot))
        {
            try
            {
                await Task.Delay(200, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task TryCancelAsync()
    {
        // Best effort, each on its own: the daemon's own watchdog and its fail-safe stay in charge.
        try
        {
            await _sendCancelCalibration();
        }
        catch (Exception)
        {
        }
        try
        {
            if (_sendCancelTachMapping is not null)
                await _sendCancelTachMapping();
        }
        catch (Exception)
        {
        }
    }
}
