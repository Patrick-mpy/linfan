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
/// <para>
/// On Windows, for a copy installed by LinFan's setup, „Install update“ (<see cref="InstallCommand"/>) downloads,
/// verifies and runs the release's setup (<see cref="IUpdateInstaller"/>); the setup closes this GUI and starts the new
/// one. Everywhere else, and when the release lists no usable setup or the signature rules refuse it, the release page
/// is offered instead.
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
    private readonly IUpdateInstaller _installer;
    private UpdateInfo? _info;
    private UpdateInstallProgress? _installProgress;
    private UpdateInstallOutcome? _installOutcome;
    private CancellationTokenSource? _installCts;
    private UpdateCheckOutcome? _outcome;
    private DateTimeOffset? _checkedAt;

    /// <param name="service">The update query; standard asks GitHub. Injectable for tests.</param>
    /// <param name="store">Source of the opt-out and the dismissed version; standard <see cref="UiSettingsStore"/>.</param>
    /// <param name="current">The running version; standard from <see cref="AppVersion"/>.</param>
    /// <param name="openUrl">Opens the release page in the browser; standard is the OS shell. Injectable for tests.</param>
    /// <param name="marshal">Runs an action on the UI thread; standard <see cref="Dispatcher.UIThread"/> (tests: synchronous).</param>
    /// <param name="clock">Time of a check, for „last checked at“ (tests pin it).</param>
    /// <param name="installer">„Install update“; standard downloads and runs the Windows setup. Injectable for tests.</param>
    public UpdateController(
        IUpdateCheckService? service = null, UiSettingsStore? store = null,
        SemVer? current = null, Func<string, Task<bool>>? openUrl = null, Action<Action>? marshal = null,
        TimeProvider? clock = null, IUpdateInstaller? installer = null)
    {
        _installer = installer ?? new UpdateInstaller();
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
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OffersInstall), nameof(OffersDownload))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private bool _newerKnown;

    /// <summary>An „Install update“ runs: download, checks, or the setup itself.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallText), nameof(IsDownloading), nameof(InstallFailed))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand), nameof(CancelInstallCommand))]
    private bool _isInstalling;

    /// <summary>
    /// „Install update“ instead of the release page: this copy can update itself, the release lists its setup, and the
    /// last attempt was not refused by the signature rules (trying again would only be refused again).
    /// </summary>
    public bool OffersInstall =>
        NewerKnown && _info?.Setup is not null && _installOutcome != UpdateInstallOutcome.Untrusted
        && _installer.IsSupported;

    /// <summary>The release page („Download …“), wherever „Install update“ is not offered.</summary>
    public bool OffersDownload => NewerKnown && !OffersInstall;

    /// <summary>The download runs - the only part that can be cancelled.</summary>
    public bool IsDownloading => IsInstalling && _installProgress?.Step == UpdateInstallStep.Downloading;

    /// <summary>The downloaded share; kept after the end, so the bar does not jump back when a message replaces the steps.</summary>
    public int InstallPercent { get; private set; }

    /// <summary>The last attempt ended without updating (anything but a cancel) - the status shows a warning sign.</summary>
    public bool InstallFailed => !IsInstalling && _installOutcome is { } o && o != UpdateInstallOutcome.Cancelled;

    /// <summary>What „Install update“ does right now, or how its last attempt ended; empty before the first.</summary>
    public string InstallText
    {
        get
        {
            if (IsInstalling)
                return _installProgress?.Step switch
                {
                    UpdateInstallStep.Verifying => Localizer.Instance["Program.UpdateVerifying"],
                    UpdateInstallStep.SetupRunning => Localizer.Instance["Program.UpdateSetupRunning"],
                    _ => Localizer.Instance.Format("Program.UpdateDownloading", InstallPercent),
                };
            return _installOutcome switch
            {
                UpdateInstallOutcome.Cancelled => Localizer.Instance["Program.UpdateCancelled"],
                UpdateInstallOutcome.DownloadFailed => Localizer.Instance["Program.UpdateDownloadFailed"],
                UpdateInstallOutcome.Corrupt => Localizer.Instance["Program.UpdateCorrupt"],
                UpdateInstallOutcome.Untrusted => Localizer.Instance["Program.UpdateUntrusted"],
                UpdateInstallOutcome.NotStarted => Localizer.Instance["Program.UpdateNotStarted"],
                UpdateInstallOutcome.SetupEnded => Localizer.Instance["Program.UpdateSetupEnded"],
                _ => "",
            };
        }
    }

    private bool _unsavedChanges;
    private bool _deviceBusy;

    /// <summary>
    /// Why „Install update“ cannot start now, empty when it can: the setup closes this GUI, so unsaved editor changes
    /// would be lost, and stopping the service would break off a calibration or test midway.
    /// </summary>
    public string InstallBlockReason =>
        _unsavedChanges ? Localizer.Instance["Program.UpdateBlockedUnsaved"]
        : _deviceBusy ? Localizer.Instance["Program.UpdateBlockedBusy"]
        : "";

    public string InstallTooltip =>
        InstallBlockReason is { Length: > 0 } reason ? reason : Localizer.Instance["Program.UpdateInstallTooltip"];

    /// <summary>Fed by the main controller with each snapshot and editor change.</summary>
    public void SetInstallBlock(bool unsavedChanges, bool deviceBusy)
    {
        if (unsavedChanges == _unsavedChanges && deviceBusy == _deviceBusy)
            return;
        _unsavedChanges = unsavedChanges;
        _deviceBusy = deviceBusy;
        OnPropertyChanged(nameof(InstallBlockReason));
        OnPropertyChanged(nameof(InstallTooltip));
        InstallCommand.NotifyCanExecuteChanged();
    }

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
                if (_info?.LatestVersion != info.LatestVersion)
                    _installOutcome = null; // a refusal was about the older release's setup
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
            NotifyOffers();
        });
    }

    /// <summary>Downloads, verifies and runs the release's setup; on success the setup closes this GUI.</summary>
    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task Install()
    {
        if (_info?.Setup is not { } setup)
            return;
        // Not disposed: it has no timer to release, and Cancel (button, Dispose) may still reach it after the end.
        var cts = new CancellationTokenSource();
        _installCts = cts;
        _installOutcome = null;
        _installProgress = new UpdateInstallProgress(UpdateInstallStep.Downloading, 0);
        InstallPercent = 0;
        OnPropertyChanged(nameof(InstallPercent));
        IsInstalling = true;
        // The installer never throws by contract; should it anyway, the button must not stay dead until a restart.
        UpdateInstallOutcome outcome = UpdateInstallOutcome.DownloadFailed;
        try
        {
            outcome = await _installer
                .InstallAsync(setup, p => _marshal(() => ShowProgress(p)), cts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            _marshal(() =>
            {
                _installCts = null;
                _installOutcome = outcome;
                _installProgress = null;
                IsInstalling = false;
                NotifyOffers();
            });
        }
    }

    private bool CanInstall() => !IsInstalling && OffersInstall && InstallBlockReason.Length == 0;

    private void ShowProgress(UpdateInstallProgress progress)
    {
        if (!IsInstalling)
            return; // a report that arrives after the end
        _installProgress = progress;
        InstallPercent = progress.Percent;
        OnPropertyChanged(nameof(InstallText));
        OnPropertyChanged(nameof(IsDownloading));
        OnPropertyChanged(nameof(InstallPercent));
        CancelInstallCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(IsDownloading))]
    private void CancelInstall() => _installCts?.Cancel();

    private void NotifyOffers()
    {
        OnPropertyChanged(nameof(OffersInstall));
        OnPropertyChanged(nameof(OffersDownload));
        OnPropertyChanged(nameof(InstallText));
        OnPropertyChanged(nameof(InstallFailed));
        InstallCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Öffnet die Release-Seite im Browser (Best-effort).</summary>
    [RelayCommand]
    private async Task OpenRelease()
    {
        if (_info is { } info)
            await _openUrl(info.ReleaseUrl);
    }

    /// <summary>
    /// Hides the banner and remembers the dismissed version (a newer one shows again). „Later“ also stops a running
    /// download - otherwise a UAC prompt would turn up out of nowhere after the banner is gone.
    /// </summary>
    [RelayCommand]
    private void Dismiss()
    {
        if (IsDownloading)
            _installCts?.Cancel();
        if (_info is { } info)
            _store.Update(s => s with { DismissedUpdateVersion = info.LatestVersion });
        UpdateAvailable = false;
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(CheckLabel));
        OnPropertyChanged(nameof(InstallText));
        OnPropertyChanged(nameof(InstallBlockReason));
        OnPropertyChanged(nameof(InstallTooltip));
    }

    public void Dispose()
    {
        Localizer.Instance.PropertyChanged -= OnLanguageChanged;
        _installCts?.Cancel();
    }
}
