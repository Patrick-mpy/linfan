// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.App.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// Steuert den rein additiven Update-Hinweis: prüft beim Start einmal die neueste GitHub-Release und zeigt
/// bei einer neueren Version ein dismissierbares Banner (Link zur Release-Seite). Respektiert den Opt-out
/// und die zuletzt weggeklickte Version - eine spätere Release zeigt wieder an. Kein Auto-Download.
/// <para>
/// Settings › Program shows the result of the last check (<see cref="StatusText"/>) and checks again on request
/// (<see cref="CheckNowCommand"/>), past the opt-out: the user asked. A dismissed version still shows there, only the
/// banner stays away.
/// </para>
/// </summary>
public partial class UpdateController : ObservableObject, IDisposable
{
    private readonly IUpdateCheckService _service;
    private readonly UiSettingsStore _store;
    private readonly SemVer _current;
    private readonly Func<string, Task<bool>> _openUrl;
    private readonly Action<Action> _marshal;
    private readonly TimeProvider _clock;
    private UpdateInfo? _info;
    private UpdateCheckOutcome? _outcome;
    private DateTimeOffset? _checkedAt;

    /// <param name="service">Update-Abfrage; Standard fragt GitHub. Injizierbar für Tests.</param>
    /// <param name="store">Quelle für Opt-out + weggeklickte Version; Standard <see cref="UiSettingsStore"/>.</param>
    /// <param name="current">Laufende Version; Standard aus <see cref="AppVersion"/>.</param>
    /// <param name="openUrl">Öffnet die Release-Seite im Browser; Standard OS-Shell. Injizierbar für Tests.</param>
    /// <param name="marshal">Führt eine Aktion auf dem UI-Thread aus; Standard <see cref="Dispatcher.UIThread"/> (Tests: synchron).</param>
    /// <param name="clock">Time of a check, for „last checked at“ (tests pin it).</param>
    public UpdateController(
        IUpdateCheckService? service = null, UiSettingsStore? store = null,
        SemVer? current = null, Func<string, Task<bool>>? openUrl = null, Action<Action>? marshal = null,
        TimeProvider? clock = null)
    {
        _service = service ?? new UpdateCheckService();
        _store = store ?? new UiSettingsStore();
        _current = current ?? (AppVersion.TryCurrent(out SemVer v) ? v : new SemVer(0, 0, 0, null));
        _openUrl = openUrl ?? UrlLauncher.OpenAsync;
        _marshal = marshal ?? (a => Dispatcher.UIThread.Post(a));
        _clock = clock ?? TimeProvider.System;
        Localizer.Instance.PropertyChanged += OnLanguageChanged;
    }

    /// <summary>True, wenn eine neuere, nicht weggeklickte Version vorliegt - steuert die Banner-Sichtbarkeit.</summary>
    [ObservableProperty] private bool _updateAvailable;

    /// <summary>Anzeigename der neueren Version (z. B. „0.2.0") für die Banner-Beschriftung.</summary>
    [ObservableProperty] private string _latestVersion = "";

    /// <summary>The last check found a newer release - dismissed or not (Settings › Program offers the download).</summary>
    [ObservableProperty] private bool _newerKnown;

    /// <summary>A check runs right now.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(CheckLabel))]
    [NotifyCanExecuteChangedFor(nameof(CheckNowCommand))]
    private bool _isChecking;

    /// <summary>The line under the version in Settings › Program: what the last check found, and when.</summary>
    public string StatusText
    {
        get
        {
            if (IsChecking)
                return Localizer.Instance["Settings.UpdateChecking"];
            string? at = _checkedAt is { } checkedAt
                ? TimeZoneInfo.ConvertTime(checkedAt, _clock.LocalTimeZone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                : null;
            return _outcome switch
            {
                UpdateCheckOutcome.NewerAvailable => Localizer.Instance.Format("Settings.UpdateNewer", LatestVersion),
                UpdateCheckOutcome.UpToDate => Localizer.Instance.Format("Settings.UpdateUpToDate", at),
                UpdateCheckOutcome.Failed => Localizer.Instance.Format("Settings.UpdateFailed", at),
                _ => Localizer.Instance["Settings.UpdateNotChecked"],
            };
        }
    }

    public string CheckLabel => Localizer.Instance[IsChecking ? "Settings.UpdateCheckingButton" : "Settings.UpdateCheckNow"];

    /// <summary>
    /// Führt den Check aus: Opt-out ⇒ nichts; sonst die neueste Release abfragen und - falls neuer und nicht
    /// die zuletzt weggeklickte Version - das Banner zeigen. Best-effort (der Service wirft nie).
    /// </summary>
    public async Task CheckAsync(CancellationToken ct = default)
    {
        UiSettings settings = _store.Load();
        if (!settings.UpdateChecksEnabled)
            return;
        await RunCheckAsync(
            banner: latest => !string.Equals(latest, settings.DismissedUpdateVersion, StringComparison.Ordinal),
            ct).ConfigureAwait(false);
    }

    /// <summary>Checks now, whatever the opt-out says; the result shows in the settings, not as a banner.</summary>
    [RelayCommand(CanExecute = nameof(CanCheckNow))]
    private Task CheckNow() => RunCheckAsync(banner: _ => false, CancellationToken.None);

    private bool CanCheckNow() => !IsChecking;

    private async Task RunCheckAsync(Func<string, bool> banner, CancellationToken ct)
    {
        _marshal(() => IsChecking = true);
        UpdateCheckResult result = await _service.CheckAsync(_current, ct).ConfigureAwait(false);
        DateTimeOffset now = _clock.GetUtcNow();
        // Property-Sets explizit auf den UI-Thread marshalen (projektüblich, wie MainController für Snapshots) -
        // unabhängig davon, auf welchem Thread der Await zurückkommt.
        _marshal(() =>
        {
            _outcome = result.Outcome;
            _checkedAt = now;
            if (result.Newer is { } info)
            {
                _info = info;
                LatestVersion = info.LatestVersion;
                NewerKnown = true;
                if (banner(info.LatestVersion))
                    UpdateAvailable = true;
            }
            else if (result.Outcome == UpdateCheckOutcome.UpToDate)
            {
                NewerKnown = false;
            }
            IsChecking = false;
        });
    }

    /// <summary>Öffnet die Release-Seite im Browser (Best-effort).</summary>
    [RelayCommand]
    private async Task OpenRelease()
    {
        if (_info is { } info)
            await _openUrl(info.ReleaseUrl);
    }

    /// <summary>Blendet das Banner aus und merkt sich die weggeklickte Version (eine neuere zeigt wieder an).</summary>
    [RelayCommand]
    private void Dismiss()
    {
        if (_info is { } info)
            _store.Update(s => s with { DismissedUpdateVersion = info.LatestVersion });
        UpdateAvailable = false;
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(CheckLabel));
    }

    public void Dispose() => Localizer.Instance.PropertyChanged -= OnLanguageChanged;
}
