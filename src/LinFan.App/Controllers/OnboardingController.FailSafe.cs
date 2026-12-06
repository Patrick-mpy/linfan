// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;

namespace LinFan.App.Controllers;

/// <summary>
/// The fail-safe limit on the profile step: a first run starts from the limit suggested for the CPU, a later one from
/// the service's. Sent with "Finish" (<c>setFailSafeTemp</c>, the service owns the value) - only when the assistant
/// changed it, so a value written into the file by hand outside the slider's range stays as it is.
/// </summary>
public partial class OnboardingController
{
    private readonly Func<int, Task<bool>>? _sendFailSafeTemp;

    // The limit the slider shows; null until a snapshot names the service's.
    private int? _failSafeLimitC;
    private bool _failSafeTouched;
    private bool _failSafeFromSuggestion;

    /// <summary>
    /// The block shows while the service reports its limit and can take a new one: connected, no dry run (the service
    /// drives no fan there), not a service that predates the command.
    /// </summary>
    public bool ShowFailSafe =>
        _sendFailSafeTemp is not null && _cachedSnapshot is { Connected: true, DryRun: false, FailSafeTempC: not null };

    private CpuThermal? Cpu => _cachedSnapshot?.Cpu;

    /// <summary>The slider's upper end: what the service accepts.</summary>
    public double FailSafeMax => _cachedSnapshot is { } snapshot ? FailSafeAdvice.MaxFor(snapshot) : FailSafeAdvice.LegacyMaxC;

    public int FailSafeSuggestedC => FailSafeAdvice.Suggested(Cpu, FailSafeMax);

    /// <summary>The slider (<see cref="ProgramController.MinLimitC"/>..<see cref="FailSafeMax"/>, two-way).</summary>
    public double FailSafeLimit
    {
        get => _failSafeLimitC ?? FailSafeSuggestedC;
        set
        {
            int picked = (int)Math.Round(Math.Clamp(value, ProgramController.MinLimitC, FailSafeMax));
            if (picked == _failSafeLimitC)
                return;
            _failSafeLimitC = picked;
            _failSafeTouched = true;
            NotifyFailSafe();
        }
    }

    private int FailSafeLimitC => (int)FailSafeLimit;

    public string FailSafeLimitText => FailSafeLimitC.ToString(CultureInfo.InvariantCulture) + " °C";

    public bool IsFailSafeSuggested => FailSafeLimitC == FailSafeSuggestedC;

    public string FailSafeChipText =>
        Localizer.Instance[IsFailSafeSuggested ? "Onboarding.FailSafeChipSuggested" : "Onboarding.FailSafeChipManual"];

    public StatusTone FailSafeChipTone => IsFailSafeSuggested ? StatusTone.Ok : StatusTone.Busy;

    public string FailSafeReason => FailSafeAdvice.Reason(Cpu, FailSafeMax);

    /// <summary>At or below the CPU's throttle point, else below where the template curves reach 100 %; empty otherwise.</summary>
    public string FailSafeWarning =>
        FailSafeAdvice.BelowThrottle(FailSafeLimitC, Cpu)
        ?? (FailSafeLimitC < ProgramController.TemplatesFullSpeedC
            ? Localizer.Instance.Format("Program.LimitWarnBelowTemplates", $"{ProgramController.TemplatesFullSpeedC:0}")
            : "");

    /// <summary>What "Finish" will do to the service's limit, while it would change it; empty otherwise.</summary>
    public string FailSafeChangeNote =>
        WillSendFailSafe && _cachedSnapshot?.FailSafeTempC is { } reported
            ? Localizer.Instance.Format("Onboarding.FailSafeChange", $"{reported:0}", FailSafeLimitC)
            : "";

    public string FailSafeResetLabel => Localizer.Instance.Format("Program.LimitSuggested", FailSafeSuggestedC);

    [RelayCommand(CanExecute = nameof(CanResetFailSafe))]
    private void ResetFailSafe() => FailSafeLimit = FailSafeSuggestedC;

    private bool CanResetFailSafe() => !IsFailSafeSuggested;

    /// <summary>Follows the service's limit and CPU until the user moves the slider.</summary>
    private void ApplyFailSafe(MonitorSnapshot snapshot)
    {
        if (!_failSafeTouched && snapshot is { Connected: true, FailSafeTempC: { } reported })
        {
            bool firstRun = snapshot.Config.OnboardingCompleted != true;
            _failSafeFromSuggestion = firstRun && reported == AppConfig.DefaultFailSafeTempC;
            _failSafeLimitC = _failSafeFromSuggestion
                ? FailSafeSuggestedC
                : (int)Math.Round(Math.Clamp(reported, ProgramController.MinLimitC, FailSafeMax));
        }
        OnPropertyChanged(nameof(ShowFailSafe));
        OnPropertyChanged(nameof(FailSafeMax));
        NotifyFailSafe();
    }

    private void NotifyFailSafe()
    {
        OnPropertyChanged(nameof(FailSafeLimit));
        OnPropertyChanged(nameof(FailSafeLimitText));
        OnPropertyChanged(nameof(FailSafeSuggestedC));
        OnPropertyChanged(nameof(IsFailSafeSuggested));
        OnPropertyChanged(nameof(FailSafeChipText));
        OnPropertyChanged(nameof(FailSafeChipTone));
        OnPropertyChanged(nameof(FailSafeReason));
        OnPropertyChanged(nameof(FailSafeWarning));
        OnPropertyChanged(nameof(FailSafeResetLabel));
        OnPropertyChanged(nameof(FailSafeChangeNote));
        ResetFailSafeCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Sends the limit if the assistant set one the service does not have yet: picked by the user, or the first run's
    /// suggestion. <c>false</c> only when a send failed.
    /// </summary>
    private async Task<bool> SendFailSafeAsync() =>
        !WillSendFailSafe || _sendFailSafeTemp is null || await _sendFailSafeTemp(FailSafeLimitC);

    private bool WillSendFailSafe =>
        ShowFailSafe && (_failSafeTouched || _failSafeFromSuggestion)
        && _cachedSnapshot?.FailSafeTempC is { } reported && FailSafeLimitC != reported;
}
