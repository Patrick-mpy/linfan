// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// MVC-Controller für Sicherung/Wiederherstellung/Reset im Einstellungen-Tab. Bewusst <b>UI-frei</b>
/// (keine Datei-Dialoge - die macht das View-Code-Behind) und über Delegates verdrahtet, damit die
/// Logik (Serialisieren, Validieren, Anwenden) ohne Daemon/Socket unit-testbar bleibt. Import/Reset
/// gehen über den IPC-Client (<see cref="ICommandSink"/>): Import <b>ersetzt</b> die Config vollständig
/// (nicht Merge), Reset setzt auf Werkszustand. Die GUI-Prefs (Theme/Akzent/Sprache/Tray) werden auf den
/// <see cref="SettingsController"/> angewandt (der persistiert sie selbst).
/// </summary>
public sealed partial class BackupController : ObservableObject
{
    /// <summary>
    /// How long an import waits for the daemon's verdict at most - past the resync's own grace (ten ticks of at most
    /// 5 s), so it only matters when no verdict can come at all, e.g. while every snapshot fails to apply.
    /// </summary>
    public static readonly TimeSpan VerdictTimeout = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Func<AppConfig> _getConfig;
    private readonly Func<AppConfig, string, Task<bool>> _sendReplace;
    private readonly Func<string, Task<bool>> _sendReset;
    private readonly SettingsController _settings;
    private readonly Func<string, Task<bool>> _armConfigResync;
    private readonly Action _cancelConfigResync;
    private readonly Func<string, Task<ConfigAck>> _awaitConfigAck;
    private readonly Action _cancelConfigAck;
    private readonly TimeProvider _clock;

    /// <param name="sendReplace">Sends the import with its request id; whether it went out.</param>
    /// <param name="sendReset">Sends the reset with its request id; whether it went out.</param>
    /// <param name="armConfigResync">
    /// Arms the editor's rebuild for the config the daemon reports next - called with the request id before a replace or
    /// reset goes out. Its task completes with <c>true</c> once the daemon reports a changed config, <c>false</c> when
    /// none came - the verdict for a daemon that does not answer.
    /// </param>
    /// <param name="cancelConfigResync">Disarms it again when nothing went out.</param>
    /// <param name="awaitConfigAck">Waits for the daemon's answer under the request id (<see cref="ConfigAckWaiter"/>).</param>
    /// <param name="cancelConfigAck">Stops that wait when nothing went out.</param>
    /// <param name="statusAutoHide">How long an auto-hiding status toast stays visible (default 4 s; injectable for tests).</param>
    /// <param name="clock">Time source of <see cref="VerdictTimeout"/> and the status toast (tests advance it by hand).</param>
    public BackupController(
        Func<AppConfig> getConfig,
        Func<AppConfig, string, Task<bool>> sendReplace,
        Func<string, Task<bool>> sendReset,
        SettingsController settings,
        Func<string, Task<bool>> armConfigResync,
        Action cancelConfigResync,
        Func<string, Task<ConfigAck>> awaitConfigAck,
        Action cancelConfigAck,
        TimeSpan? statusAutoHide = null,
        TimeProvider? clock = null)
    {
        _getConfig = getConfig;
        _sendReplace = sendReplace;
        _sendReset = sendReset;
        _settings = settings;
        _armConfigResync = armConfigResync;
        _cancelConfigResync = cancelConfigResync;
        _awaitConfigAck = awaitConfigAck;
        _cancelConfigAck = cancelConfigAck;
        _clock = clock ?? TimeProvider.System;
        Status = new TransientStatus(statusAutoHide, _clock);
    }

    /// <summary>Zuletzt erzeugte Status-/Ergebnismeldung (an den transienten Status-Toast gebunden).</summary>
    public TransientStatus Status { get; }

    /// <summary>
    /// An import or reset is on its way - the view locks both: a second one would supersede the first one's resync, and
    /// its verdict would turn into "not confirmed".
    /// </summary>
    [ObservableProperty] private bool _isBusy;

    /// <summary>Standard-Dateiname für den Speichern-Dialog des Exports.</summary>
    public static string DefaultFileName => "linfan-backup.json";

    /// <summary>Serialisiert die aktuelle Daemon-Config + GUI-Prefs als Backup-JSON (das Schreiben macht die View).</summary>
    public string BuildBackupJson()
    {
        var backup = new LinFanBackup
        {
            Config = _getConfig(),
            Ui = new BackupUiPrefs
            {
                Theme = _settings.Theme,
                Accent = _settings.Accent,
                AccentCustom = _settings.AccentCustom,
                Language = _settings.Language,
                MinimizeToTray = _settings.MinimizeToTray,
            },
        };
        return JsonSerializer.Serialize(backup, Json);
    }

    /// <summary>Setzt die Export-Erfolgsmeldung (von der View nach erfolgreichem Schreiben aufgerufen).</summary>
    public void ReportExported() => SetStatus(Localizer.Instance["Settings.BackupExported"], autoHide: true);

    /// <summary>Reports a failed export (called by the view's catch block; keeps severity handling here).</summary>
    public void ReportExportFailed() => SetStatus(Localizer.Instance["Settings.ExportFailed"], isError: true);

    /// <summary>Reports an unreadable import file (called by the view's catch block).</summary>
    public void ReportImportReadFailed() => SetStatus(Localizer.Instance["Settings.ImportFailedParse"], isError: true);

    /// <summary>
    /// Reads and checks a backup file's content - before the view asks for confirmation: a file that cannot be imported
    /// needs none. <c>null</c> (with the error toast) when it is no backup this app can import. Never throws.
    /// </summary>
    public BackupImport? ReadImport(string json)
    {
        LinFanBackup? backup;
        try
        {
            backup = JsonSerializer.Deserialize<LinFanBackup>(json, Json);
        }
        catch (JsonException)
        {
            return FailRead(Localizer.Instance["Settings.ImportFailedParse"]);
        }

        // A hand-edited file may carry an explicit null anywhere; the lists counted below must exist. Deeper nulls
        // surface when the config is mapped for the daemon (see ImportAsync).
        if (backup?.Config is not { } config || backup.Ui is null
            || config.Fans is null || config.Curves is null || config.Profiles is null || config.Sensors is null)
            return FailRead(Localizer.Instance["Settings.ImportFailedParse"]);

        if (backup.FormatVersion > LinFanBackup.CurrentFormatVersion)
            return FailRead(Localizer.Instance.Format("Settings.ImportFailedVersion", backup.FormatVersion));

        // A profile carries its own curves; a backup from before profiles only has the running set.
        int curves = config.Profiles.Count > 0
            ? config.Profiles.Sum(p => p?.Curves?.Count ?? 0)
            : config.Curves.Count;
        return new BackupImport(backup,
            Localizer.Instance.Format("Settings.ImportConfirmMessage", config.Fans.Count, config.Profiles.Count, curves));
    }

    /// <summary>
    /// Replaces the daemon config with the backup's (ReplaceConfig) once the user confirmed. Success is reported only
    /// once the daemon says it took the config - a sent command only says the bytes left; the daemon may refuse it (its
    /// limits), fail to save it, or the connection drop before it applies it. A daemon that does not answer is judged by
    /// the config it reports back, and a backup equal to the running config then has nothing to report and is no
    /// failure. Only on success follow theme, language and tray; whether to look for updates stays the user's own choice
    /// - a foreign backup must not opt them out. Never throws.
    /// </summary>
    public async Task<BackupImportResult> ImportAsync(BackupImport import)
    {
        IsBusy = true;
        try
        {
            return await ReplaceAsync(import);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<BackupImportResult> ReplaceAsync(BackupImport import)
    {
        // The schema version does not cross IPC (the daemon takes a replaced config as current), so an older backup is
        // lifted here - e.g. a hidden fan with a curve, which schema 3 still drove, comes back shown.
        AppConfig config = SchemaMigration.Upgrade(import.Backup.Config, out _);
        // Equal to the running config, nothing will change: no rebuild is armed - a change in the meantime (a profile switch
        // elsewhere) would rebuild the editor and read as "imported". A daemon that answers is still waited for (it may
        // refuse or fail to save it); one that does not gets "already current" at once.
        bool alreadyCurrent = MainController.ConfigSignature(config) == MainController.ConfigSignature(_getConfig());

        SetStatus(Localizer.Instance["Settings.BackupImporting"]);
        string requestId = Guid.NewGuid().ToString("N");
        Task<ConfigAck> answer = _awaitConfigAck(requestId);
        Task<bool>? reportedBack = alreadyCurrent ? null : _armConfigResync(requestId);
        bool sent;
        try
        {
            sent = await _sendReplace(config, requestId);
        }
        catch (Exception)
        {
            // A damaged backup (a null list deep inside) makes the mapping to the IPC DTO (ToIpcConfig) throw. The import
            // never throws - report the file as unusable instead of tearing down the GUI.
            CancelWaits(reportedBack);
            return Fail(Localizer.Instance["Settings.ImportFailedParse"]);
        }
        if (!sent)
        {
            CancelWaits(reportedBack);
            return Fail(Localizer.Instance["Settings.ImportFailedDaemon"]);
        }

        ConfigAck ack = await WithinVerdictTimeoutAsync(answer, new ConfigAck(ConfigAckKind.NoAnswer));
        string? corrected = null;
        switch (ack)
        {
            case { Kind: ConfigAckKind.Unsupported }:
                if (reportedBack is not null && !await WithinVerdictTimeoutAsync(reportedBack, false))
                    return Fail(Localizer.Instance["Settings.ImportNotConfirmed"]);
                break;
            case { Kind: ConfigAckKind.Answered, Outcome: ConfigChangeOutcome.Applied }:
                break;
            case { Kind: ConfigAckKind.Answered, Outcome: ConfigChangeOutcome.Corrected }:
                corrected = "Settings.BackupImportedCorrected";
                break;
            case { Kind: ConfigAckKind.Answered, Outcome: ConfigChangeOutcome.OverLimits }:
                return Fail(Localizer.Instance["Settings.ImportRejectedLimits"]);
            case { Kind: ConfigAckKind.Answered, Outcome: ConfigChangeOutcome.Failed }:
                return Fail(Localizer.Instance["Settings.ImportFailedService"]);
            case { Kind: ConfigAckKind.Answered, Outcome: ConfigChangeOutcome.Superseded }:
                return Fail(Localizer.Instance["Settings.ConfigSuperseded"]);
            default: // no answer, or one this GUI does not know
                return Fail(Localizer.Instance["Settings.ImportNotConfirmed"]);
        }

        BackupUiPrefs ui = import.Backup.Ui;
        _settings.Theme = ui.Theme;
        // The own colour first - picking "custom" without one would start from the colour on screen. A backup without a
        // usable one (older, never set, or no colour) leaves the remembered own colour alone.
        if (ColorContrast.TryParseHex(ui.AccentCustom, out _))
            _settings.AccentCustom = ui.AccentCustom;
        _settings.Accent = ui.Accent;
        _settings.Language = ui.Language;
        _settings.MinimizeToTray = ui.MinimizeToTray;

        // After the language: the message comes in the one the backup brought along. A corrected import stays on screen
        // - the user may want to check what the daemon changed.
        if (corrected is not null)
        {
            string correctedMessage = Localizer.Instance.Format(corrected, ack.Corrections);
            SetStatus(correctedMessage);
            return new BackupImportResult(true, correctedMessage);
        }
        string message = Localizer.Instance[alreadyCurrent ? "Settings.BackupAlreadyCurrent" : "Settings.BackupImported"];
        SetStatus(message, autoHide: true);
        return new BackupImportResult(true, message);
    }

    /// <summary>The daemon's verdict, or <paramref name="none"/> once <see cref="VerdictTimeout"/> passed without one.</summary>
    private async Task<T> WithinVerdictTimeoutAsync<T>(Task<T> verdict, T none)
    {
        using var cts = new CancellationTokenSource();
        Task timeout = Task.Delay(VerdictTimeout, _clock, cts.Token);
        Task first = await Task.WhenAny(verdict, timeout);
        cts.Cancel();
        return first == verdict ? await verdict : none;
    }

    /// <summary>Nothing went out: wait neither for the answer nor for a change.</summary>
    private void CancelWaits(Task<bool>? reportedBack)
    {
        _cancelConfigAck();
        if (reportedBack is not null)
            _cancelConfigResync();
    }

    /// <summary>
    /// Setzt die Daemon-Config auf Werkszustand zurück (die View bestätigt vorher modal). Reports success once the daemon
    /// says so; a daemon that does not answer gets the success report as soon as the command went out. Returns whether
    /// the reset is confirmed (or, without an answer, sent).
    /// </summary>
    public async Task<bool> ResetAsync()
    {
        IsBusy = true;
        try
        {
            string requestId = Guid.NewGuid().ToString("N");
            Task<ConfigAck> answer = _awaitConfigAck(requestId);
            Task<bool> reportedBack = _armConfigResync(requestId); // the editor rebuilds once the daemon reports the factory state
            if (!await _sendReset(requestId))
            {
                CancelWaits(reportedBack);
                SetStatus(Localizer.Instance["Settings.ResetFailedDaemon"], isError: true);
                return false;
            }

            SetStatus(Localizer.Instance["Settings.Resetting"]);
            ConfigAck ack = await WithinVerdictTimeoutAsync(answer, new ConfigAck(ConfigAckKind.NoAnswer));
            string? error = ack switch
            {
                { Kind: ConfigAckKind.Unsupported } => null,
                { Kind: ConfigAckKind.Answered, Outcome: ConfigChangeOutcome.Applied or ConfigChangeOutcome.Corrected } => null,
                { Kind: ConfigAckKind.Answered, Outcome: ConfigChangeOutcome.Failed or ConfigChangeOutcome.OverLimits }
                    => "Settings.ResetFailedService",
                { Kind: ConfigAckKind.Answered, Outcome: ConfigChangeOutcome.Superseded } => "Settings.ConfigSuperseded",
                _ => "Settings.ResetNotConfirmed",
            };
            if (error is not null)
            {
                SetStatus(Localizer.Instance[error], isError: true);
                return false;
            }
            SetStatus(Localizer.Instance["Settings.ConfigReset"], autoHide: true);
            return true;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private BackupImport? FailRead(string message)
    {
        SetStatus(message, isError: true);
        return null;
    }

    private BackupImportResult Fail(string message)
    {
        SetStatus(message, isError: true);
        return new BackupImportResult(false, message);
    }

    private void SetStatus(string text, bool autoHide = false, bool isError = false) =>
        Status.Set(text, autoHide, isError);
}

/// <summary>Ergebnis eines Import-Versuchs: Erfolg + eine (bereits lokalisierte) Meldung für die View.</summary>
public sealed record BackupImportResult(bool Success, string Message);
