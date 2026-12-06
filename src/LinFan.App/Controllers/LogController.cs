// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using LinFan.App.Localization;
using LinFan.App.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// The log block of Settings › Diagnostics: the live log of service and window (<see cref="LogBook"/>) with its filters, the
/// switch for debug detail, in development builds the plausibility trace, and the diagnosis ZIP. Fed by
/// <see cref="MainController"/> with each snapshot it applies; the clipboard and the save dialog are the view's.
/// </summary>
public sealed partial class LogController : ObservableObject, IDisposable
{
    /// <summary>Rows shown at most - the newest; copy and diagnosis take every record held.</summary>
    public const int MaxShown = 200;

    /// <summary>Fresh snapshots a switch waits for the service to report it before it shows the service's state again.</summary>
    public const int ConfirmTicks = ServiceSwitch.ConfirmTicks;

    /// <summary>How long the copy button says so.</summary>
    public static readonly TimeSpan CopiedFeedback = TimeSpan.FromSeconds(2);

    private readonly LogBook _book;
    private readonly string _guiLogPath;
    private readonly Func<string>? _backupJson;
    private readonly Func<Task<ServiceLogReading>>? _requestServiceLog;
    private readonly TimeProvider _clock;
    private readonly Action<Action> _post;
    private long _seenVersion = -1;
    private MonitorSnapshot? _snapshot;
    private readonly ServiceSwitch _verbose;
    private readonly ServiceSwitch _trace;
    private readonly DelayedAction _copiedReset;

    /// <param name="sendVerbose">Sends the switch to the service; <c>null</c> without a connection to one.</param>
    /// <param name="backupJson">The configuration as a backup would hold it, for the diagnosis.</param>
    /// <param name="post">Runs a write-back after the switch's own change has finished (tests: at once).</param>
    /// <param name="sendPlausibilityTrace">Sends the plausibility trace switch; <c>null</c> without a connection to a service.</param>
    /// <param name="requestServiceLog">
    /// Asks the service for its log file, for the diagnosis; <c>null</c> without a connection to one.
    /// </param>
    public LogController(Func<bool, Task<bool>>? sendVerbose, LogBook? book = null, string? guiLogPath = null,
        Func<string>? backupJson = null, TimeProvider? clock = null, Action<Action>? post = null,
        Func<bool, Task<bool>>? sendPlausibilityTrace = null, Func<Task<ServiceLogReading>>? requestServiceLog = null)
    {
        _book = book ?? LogBook.Default;
        _guiLogPath = guiLogPath ?? GuiErrorLog.Default.FilePath;
        _backupJson = backupJson;
        _requestServiceLog = requestServiceLog;
        _clock = clock ?? TimeProvider.System;
        _copiedReset = new DelayedAction(_clock);
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        _verbose = new ServiceSwitch(sendVerbose, _post, NotifyVerbose);
        _trace = new ServiceSwitch(sendPlausibilityTrace, _post, NotifyTrace);
        Refresh();
        Localizer.Instance.PropertyChanged += OnLanguageChanged;
    }

    /// <summary>The newest rows that pass the filter, oldest first.</summary>
    public ObservableCollection<LogLine> Lines { get; } = new();

    /// <summary>0 all, 1 warnings and errors, 2 errors only.</summary>
    [ObservableProperty] private int _filterIndex;

    partial void OnFilterIndexChanged(int value) => Refresh(force: true);

    [ObservableProperty] private int _warningCount;

    [ObservableProperty] private int _errorCount;

    public string AllLabel => Localizer.Instance["Program.LogFilterAll"];

    public string WarningsLabel => Localizer.Instance.Format("Program.LogFilterWarnings", WarningCount);

    public string ErrorsLabel => Localizer.Instance.Format("Program.LogFilterErrors", ErrorCount);

    partial void OnWarningCountChanged(int value) => OnPropertyChanged(nameof(WarningsLabel));

    partial void OnErrorCountChanged(int value) => OnPropertyChanged(nameof(ErrorsLabel));

    public bool IsEmpty => Lines.Count == 0;

    public string EmptyText => Localizer.Instance[FilterIndex switch
    {
        1 => "Program.LogEmptyWarnings",
        2 => "Program.LogEmptyErrors",
        _ => "Program.LogEmpty",
    }];

    /// <summary>Connected to a service that streams its log.</summary>
    public bool IsLive => _snapshot is { Connected: true, ServiceLogStreams: true };

    /// <summary>Why the view shows no live service log - offline, or a service that predates it; empty while live.</summary>
    public string NotLiveText => _snapshot switch
    {
        { Connected: true, ServiceLogStreams: false } => Localizer.Instance["Program.LogOldService"],
        { Connected: true } => "",
        { Problem: ConnectionProblem.Connecting } => "", // no flash of "unreachable" at every start
        _ => Localizer.Instance["Program.LogOffline"],
    };

    public bool ShowNotLive => NotLiveText.Length > 0;

    // --- Debug detail -----------------------------------------------------------------------------------------------

    public bool CanVerbose => IsLive && _verbose.CanSend;

    public bool Verbose
    {
        get => _verbose.Value;
        set
        {
            if (!_verbose.Set(value, CanVerbose))
            {
                // Refused (locked): the switch shows the state again once its own change is through.
                _post(() => OnPropertyChanged());
                return;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(VerboseText));
        }
    }

    public string VerboseText => Verbose && _snapshot?.VerboseLogUntil is { } until && !_verbose.IsPending
        ? Localizer.Instance.Format("Program.LogVerboseUntil",
            until.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture))
        : Localizer.Instance.Format("Program.LogVerboseDesc", Ipc.Messages.IpcCommand.VerboseLogMinutes);

    private void NotifyVerbose()
    {
        OnPropertyChanged(nameof(Verbose));
        OnPropertyChanged(nameof(VerboseText));
        OnPropertyChanged(nameof(CanVerbose));
    }

    // --- Plausibility trace (the view shows it in development builds only) ------------------------------------------

    /// <summary>
    /// A service that can trace (it reports the switch) and acts on it: a dry run compares no speeds, so traces nothing.
    /// </summary>
    public bool CanPlausibilityTrace =>
        _snapshot is { Connected: true, DryRun: false, PlausibilityTrace: not null } && _trace.CanSend;

    public bool PlausibilityTrace
    {
        get => _trace.Value;
        set
        {
            if (!_trace.Set(value, CanPlausibilityTrace))
            {
                _post(() => OnPropertyChanged());
                return;
            }
            OnPropertyChanged();
        }
    }

    private void NotifyTrace()
    {
        OnPropertyChanged(nameof(PlausibilityTrace));
        OnPropertyChanged(nameof(CanPlausibilityTrace));
    }

    // --- Feed -------------------------------------------------------------------------------------------------------

    /// <summary>Takes a snapshot: connection, debug state, and whatever the log book got since the last one.</summary>
    public void Apply(MonitorSnapshot snapshot, bool fresh)
    {
        _snapshot = snapshot;
        bool verbose = snapshot.Connected && snapshot.VerboseLogUntil is not null;
        _book.WindowVerbose = verbose;
        _verbose.Report(verbose, snapshot.Connected, fresh);
        _trace.Report(snapshot.Connected && snapshot.PlausibilityTrace == true, snapshot.Connected, fresh);
        NotifyVerbose();
        NotifyTrace();
        OnPropertyChanged(nameof(IsLive));
        OnPropertyChanged(nameof(NotLiveText));
        OnPropertyChanged(nameof(ShowNotLive));
        Refresh();
    }

    private void Refresh(bool force = false)
    {
        long version = _book.Version;
        if (!force && version == _seenVersion)
            return;
        _seenVersion = version;

        IReadOnlyList<LogEntry> entries = _book.Entries();
        WarningCount = entries.Count(e => e.Level >= LogSeverity.Warning);
        ErrorCount = entries.Count(e => e.Level == LogSeverity.Error);
        List<LogEntry> shown = entries.Where(Passes).TakeLast(MaxShown).ToList();

        // Rows the list already has stay (same records, in order): new ones are appended and the oldest dropped, so the
        // list does not rebuild - and jump - every second.
        int keep = 0;
        int start = shown.Count == 0 ? -1 : IndexOfEntry(shown[0]);
        if (start >= 0)
        {
            int tail = Lines.Count - start;
            bool continues = tail <= shown.Count
                && Enumerable.Range(0, tail).All(k => ReferenceEquals(Lines[start + k].Entry, shown[k]));
            if (continues)
            {
                for (int i = 0; i < start; i++)
                    Lines.RemoveAt(0);
                keep = tail;
            }
        }
        if (keep == 0)
            Lines.Clear();
        foreach (LogEntry entry in shown.Skip(keep))
            Lines.Add(new LogLine(entry));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
    }

    private int IndexOfEntry(LogEntry entry)
    {
        for (int i = 0; i < Lines.Count; i++)
        {
            if (ReferenceEquals(Lines[i].Entry, entry))
                return i;
        }
        return -1;
    }

    private bool Passes(LogEntry e) => FilterIndex switch
    {
        1 => e.Level >= LogSeverity.Warning,
        2 => e.Level == LogSeverity.Error,
        _ => true,
    };

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e) => Relabel();

    public void Dispose() => Localizer.Instance.PropertyChanged -= OnLanguageChanged;

    private void Relabel()
    {
        OnPropertyChanged(nameof(AllLabel));
        OnPropertyChanged(nameof(WarningsLabel));
        OnPropertyChanged(nameof(ErrorsLabel));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(NotLiveText));
        OnPropertyChanged(nameof(CopyLabel));
        NotifyVerbose();
        // Rows name their origin in the current language.
        var rows = Lines.ToList();
        Lines.Clear();
        foreach (LogLine row in rows)
            Lines.Add(new LogLine(row.Entry));
    }

    // --- Copy and diagnosis -----------------------------------------------------------------------------------------

    [ObservableProperty] private bool _isCopied;

    partial void OnIsCopiedChanged(bool value) => OnPropertyChanged(nameof(CopyLabel));

    public string CopyLabel => Localizer.Instance[IsCopied ? "Program.LogCopied" : "Program.LogCopy"];

    /// <summary>Every record held that passes the filter, one per line, without who and where.</summary>
    public string CopyText(DiagnosisRedactor? redactor = null) =>
        (redactor ?? DiagnosisRedactor.ForCurrentUser()).Redact(
            string.Join(Environment.NewLine, _book.Entries().Where(Passes).Select(LogLine.Format)));

    /// <summary>The view copied <see cref="CopyText"/>.</summary>
    public void MarkCopied()
    {
        IsCopied = true;
        _copiedReset.Schedule(CopiedFeedback, () => IsCopied = false);
    }

    /// <summary>What "Save diagnosis" last came to; empty before.</summary>
    [ObservableProperty] private string _diagnosisResult = "";

    [ObservableProperty] private bool _diagnosisFailed;

    /// <summary>The diagnosis is being gathered - waiting for the service's log file can take a few seconds.</summary>
    [ObservableProperty] private bool _isDiagnosisBusy;

    public string DiagnosisFileName =>
        $"linfan-diagnosis-{_clock.GetLocalNow().ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}.zip";

    /// <summary>
    /// Writes the diagnosis ZIP into <paramref name="target"/>: the live log, the GUI's log file, versions and system,
    /// the current state and - while connected - the configuration as a backup holds it and the service's log file, as
    /// far as the service sends it (info.txt says why not). The parts are gathered here (UI thread), the files read and
    /// the archive written off it.
    /// </summary>
    public async Task WriteDiagnosisAsync(Stream target, DiagnosisRedactor? redactor = null)
    {
        IsDiagnosisBusy = true;
        DiagnosisFailed = false;
        DiagnosisResult = Localizer.Instance["Program.DiagnosisCollecting"];
        try
        {
            // Unreadable data comes from a service that is there - one that may still send its log.
            ServiceLogReading serviceLog = _requestServiceLog is not null
                && _snapshot is { Connected: true } or { Problem: ConnectionProblem.UnreadableData }
                ? await _requestServiceLog()
                : ServiceLogReading.NotConnected;
            var files = new List<KeyValuePair<string, string>>
            {
                new("info.txt", InfoText(serviceLog)),
                new("state.txt", StateText()),
                new("log.txt", string.Join(Environment.NewLine, _book.Entries().Select(LogLine.Format))),
            };
            if (_snapshot is { Connected: true } && _backupJson is not null)
                files.Add(new("config.json", _backupJson()));
            if (serviceLog.Outcome == ServiceLogOutcome.Received)
                files.Add(new("service.log", serviceLog.Text));
            string guiLog = _guiLogPath;
            redactor ??= DiagnosisRedactor.ForCurrentUser();
            await Task.Run(() =>
            {
                files.Add(new("gui.log.1", DiagnosisBundle.ReadFile(guiLog + ".1")));
                files.Add(new("gui.log", DiagnosisBundle.ReadFile(guiLog)));
                DiagnosisBundle.Write(target, files, redactor);
            });
        }
        finally
        {
            IsDiagnosisBusy = false;
        }
    }

    /// <summary>The view saved the diagnosis, or could not.</summary>
    public void ReportDiagnosis(bool saved)
    {
        DiagnosisFailed = !saved;
        DiagnosisResult = Localizer.Instance[saved ? "Program.DiagnosisSaved" : "Program.DiagnosisFailed"];
    }

    private string InfoText(ServiceLogReading serviceLog)
    {
        MonitorSnapshot? s = _snapshot;
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"LinFan diagnosis, {_clock.GetLocalNow():yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"GUI:        {AppVersion.InformationalRaw}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Service:    {s?.DaemonVersion ?? "unknown"}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"System:     {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Runtime:    {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Connection: {(s is null ? "unknown" : s.Problem.ToString())}");
        if (s is { Connected: true })
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Dry run:    {(s.DryRun ? "yes" : "no")}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Fail-safe:  {s.FailSafe?.ToString() ?? "unknown"}, limit {s.FailSafeTempC?.ToString("0.#", CultureInfo.InvariantCulture) ?? "unknown"} °C");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Config:     {s.ServiceConfigPath ?? "unknown"}{(s.ConfigProblem is { } p ? $" ({p})" : "")}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Log file:   {s.ServiceLogPath ?? "none"}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Live log:   {(s.ServiceLogStreams ? "yes" : "no (service predates it)")}, debug {(s.VerboseLogUntil is { } u ? $"until {u.ToLocalTime():HH:mm zzz}" : "off")}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Trace:      {s.PlausibilityTrace switch { true => "on", false => "off", null => "unavailable" }}");
        }
        sb.AppendLine(CultureInfo.InvariantCulture, $"Service log: {ServiceLogNote(serviceLog)}");
        return sb.ToString();
    }

    /// <summary>Whether service.log is in the ZIP, and if not, why - for whoever reads the diagnosis.</summary>
    private static string ServiceLogNote(ServiceLogReading serviceLog) => serviceLog.Outcome switch
    {
        ServiceLogOutcome.Received when serviceLog.Text.Length == 0 =>
            "none - the service's log file holds nothing it sends",
        ServiceLogOutcome.Received => "service.log, the service's log file without its IPC records",
        ServiceLogOutcome.NotConnected => "not included - not connected to the service",
        ServiceLogOutcome.NotSupported => "not included - the service is older than this GUI and cannot send it",
        ServiceLogOutcome.NoAnswer => "not included - the service did not answer in time",
        ServiceLogOutcome.NoFileLog => "not included - the service writes no log file (LINFAN_LOG)",
        ServiceLogOutcome.Missing => "not included - the service's log file does not exist yet",
        ServiceLogOutcome.Unreadable => "not included - the service could not read its log file",
        _ => "not included - the service gave a reason this GUI does not know",
    };

    private string StateText()
    {
        if (_snapshot is not { Connected: true } s)
            return "";
        var sb = new StringBuilder();
        sb.AppendLine("Sensors");
        foreach (SensorReading r in s.Sensors)
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {r.Id}  \"{r.Name}\"  {r.Kind}  {r.Value:0.#} {r.Unit}");
        sb.AppendLine("Fans");
        foreach (FanReading f in s.Fans)
        {
            string readOnly = f.CanControl ? "" : $"  read-only ({f.ReadOnlyReason?.ToString() ?? "?"})";
            string tach = f.Tachometer is { } t ? $"  tach {t}" : "";
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"  {f.Id}  \"{f.Name}\"  {f.Rpm:0} RPM  pwm {f.Pwm}  {f.ControlState?.ToString() ?? "?"}{readOnly}{tach}");
        }
        if (s.HardwareChanges is { Count: > 0 } changes)
            sb.AppendLine(CultureInfo.InvariantCulture, $"Hardware changes: {changes.Count}");
        if (s.LatchedPumps is { Count: > 0 } latched)
            sb.AppendLine(CultureInfo.InvariantCulture, $"Pumps held at full speed: {string.Join(", ", latched)}");
        return sb.ToString();
    }
}
