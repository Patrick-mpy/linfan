// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO.Compression;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;

namespace LinFan.App.Tests;

/// <summary>The log block of Settings › Diagnostics (<see cref="LogController"/>).</summary>
public sealed class LogControllerTests
{
    private readonly LogBook _book = new();
    private readonly ManualClock _clock = new();
    private readonly List<bool> _sent = new();
    private bool _sendWorks = true;
    private int _second;

    private LogController New(Func<string>? backupJson = null, Func<Task<ServiceLogReading>>? requestServiceLog = null) =>
        new(v => { _sent.Add(v); return Task.FromResult(_sendWorks); }, _book,
            Path.Combine(Path.GetTempPath(), $"linfan-logtest-{Guid.NewGuid():N}", "gui.log"), backupJson, _clock, post: a => a(),
            requestServiceLog: requestServiceLog);

    private void Log(LogSeverity level, string message) =>
        _book.AddService([new LogEntry(DateTimeOffset.UnixEpoch.AddSeconds(++_second), level, true, "ControlLoopService", message)]);

    private static MonitorSnapshot Live(bool streams = true, DateTimeOffset? verboseUntil = null) =>
        new("ok", [new SensorReading("t", "CPU", SensorKind.Temperature, "°C", 50)],
            [new FanReading("f", "Front", 900, 100, CanControl: true)], AppConfig.Empty, Connected: true,
            DaemonVersion: "1.2.3", ServiceLogStreams: streams, VerboseLogUntil: verboseUntil);

    private static MonitorSnapshot Offline() => MonitorSnapshot.Unavailable("offline", ConnectionProblem.Unreachable);

    [Fact]
    public void TheFilters_CountAndKeepTheirRows()
    {
        Log(LogSeverity.Info, "started");
        Log(LogSeverity.Warning, "slow");
        Log(LogSeverity.Error, "broken");
        var co = New();
        co.Apply(Live(), fresh: true);

        Assert.Equal(["started", "slow", "broken"], co.Lines.Select(l => l.Message));
        Assert.Equal("Warnungen · 2", co.WarningsLabel);
        Assert.Equal("Fehler · 1", co.ErrorsLabel);

        co.FilterIndex = 1;
        Assert.Equal(["slow", "broken"], co.Lines.Select(l => l.Message));
        co.FilterIndex = 2;
        Assert.Equal(["broken"], co.Lines.Select(l => l.Message));
    }

    [Fact]
    public void AnEmptyFilter_SaysSo()
    {
        Log(LogSeverity.Info, "started");
        var co = New();
        co.Apply(Live(), fresh: true);
        co.FilterIndex = 2;

        Assert.True(co.IsEmpty);
        Assert.Equal("Keine Fehler.", co.EmptyText);
    }

    [Fact]
    public void NewRecords_AreAppended_TheRowsAlreadyShownStay()
    {
        Log(LogSeverity.Info, "one");
        var co = New();
        co.Apply(Live(), fresh: true);
        LogLine first = co.Lines[0];

        Log(LogSeverity.Info, "two");
        co.Apply(Live(), fresh: true);

        Assert.Same(first, co.Lines[0]);
        Assert.Equal(["one", "two"], co.Lines.Select(l => l.Message));
    }

    [Fact]
    public void OnlyTheNewestRowsAreShown()
    {
        for (int i = 0; i < LogController.MaxShown + 10; i++)
            Log(LogSeverity.Info, $"r{i}");
        var co = New();
        co.Apply(Live(), fresh: true);
        Log(LogSeverity.Info, "last");
        co.Apply(Live(), fresh: true);

        Assert.Equal(LogController.MaxShown, co.Lines.Count);
        Assert.Equal("last", co.Lines[^1].Message);
        Assert.Equal("r11", co.Lines[0].Message);
    }

    [Fact]
    public void NotLive_SaysWhy_AndLocksTheSwitch()
    {
        var co = New();
        co.Apply(Offline(), fresh: true);
        Assert.False(co.IsLive);
        Assert.Equal("Der Dienst ist nicht erreichbar. Zu sehen ist sein letzter Stand.", co.NotLiveText);
        Assert.False(co.CanVerbose);

        co.Apply(Live(streams: false), fresh: true);
        Assert.StartsWith("Der Dienst ist älter", co.NotLiveText);
        co.Verbose = true;
        Assert.False(co.Verbose);
        Assert.Empty(_sent);

        co.Apply(Live(), fresh: true);
        Assert.True(co.IsLive);
        Assert.False(co.ShowNotLive);
        Assert.True(co.CanVerbose);
    }

    [Fact]
    public void WhileConnecting_NothingClaimsTheServiceIsUnreachable()
    {
        var co = New();
        co.Apply(MonitorSnapshot.Unavailable("…", ConnectionProblem.Connecting), fresh: true);
        Assert.False(co.ShowNotLive);
    }

    [Fact]
    public void TheSwitch_SendsAndWaitsForTheService_AndGoesBackIfItDoesNotTakeIt()
    {
        var co = New();
        co.Apply(Live(), fresh: true);

        co.Verbose = true;
        Assert.Equal([true], _sent);
        Assert.True(co.Verbose);
        Assert.False(_book.WindowVerbose); // the window follows the service's state, not the switch

        for (int i = 0; i < LogController.ConfirmTicks; i++)
            co.Apply(Live(), fresh: true);
        Assert.False(co.Verbose);

        co.Verbose = true;
        DateTimeOffset until = new(2026, 11, 16, 9, 30, 0, TimeSpan.Zero);
        co.Apply(Live(verboseUntil: until), fresh: true);
        Assert.True(co.Verbose);
        Assert.True(_book.WindowVerbose);
        Assert.Contains(until.ToLocalTime().ToString("HH:mm"), co.VerboseText);
    }

    [Fact]
    public void ASendThatDoesNotGoOut_GoesBackAtOnce()
    {
        _sendWorks = false;
        var co = New();
        co.Apply(Live(), fresh: true);

        co.Verbose = true;

        Assert.False(co.Verbose);
    }

    // --- plausibility trace ------------------------------------------------------------------------------------------

    private readonly List<bool> _traceSent = new();

    private LogController NewWithTrace() =>
        new(v => { _sent.Add(v); return Task.FromResult(_sendWorks); }, _book,
            Path.Combine(Path.GetTempPath(), $"linfan-logtest-{Guid.NewGuid():N}", "gui.log"), clock: _clock, post: a => a(),
            sendPlausibilityTrace: v => { _traceSent.Add(v); return Task.FromResult(_sendWorks); });

    private static MonitorSnapshot Traced(bool? trace, bool dryRun = false) =>
        Live() with { PlausibilityTrace = trace, DryRun = dryRun };

    [Fact]
    public void TheTraceSwitch_ShowsTheServicesState_AndWaitsForItToTakeAChange()
    {
        var co = NewWithTrace();
        co.Apply(Traced(true), fresh: true);
        Assert.True(co.PlausibilityTrace);

        co.PlausibilityTrace = false;
        Assert.Equal([false], _traceSent);
        Assert.False(co.PlausibilityTrace);
        Assert.Empty(_sent); // not the debug switch

        for (int i = 0; i < LogController.ConfirmTicks; i++)
            co.Apply(Traced(true), fresh: true);
        Assert.True(co.PlausibilityTrace); // the service did not take it over

        co.PlausibilityTrace = false;
        co.Apply(Traced(false), fresh: true);
        Assert.False(co.PlausibilityTrace);
    }

    [Theory]
    [InlineData(null, false)]  // a service without the switch, or without a log folder to trace to
    [InlineData(false, true)]  // a dry run compares no speeds
    public void TheTraceSwitch_IsLocked_WhereTheServiceCannotTrace(bool? trace, bool dryRun)
    {
        var co = NewWithTrace();
        co.Apply(Traced(trace, dryRun), fresh: true);

        co.PlausibilityTrace = true;

        Assert.False(co.CanPlausibilityTrace);
        Assert.False(co.PlausibilityTrace);
        Assert.Empty(_traceSent);
    }

    [Fact]
    public void Copy_TakesTheFilteredRecords_WithoutWhoAndWhere()
    {
        Log(LogSeverity.Info, "config /home/anna/x");
        Log(LogSeverity.Error, "anna-laptop failed");
        var co = New();
        co.Apply(Live(), fresh: true);
        co.FilterIndex = 2;

        string text = co.CopyText(new DiagnosisRedactor("/home/anna", "anna", "anna-laptop"));

        Assert.Single(text.Split(Environment.NewLine));
        Assert.EndsWith("ControlLoopService: <host> failed", text);
        Assert.Contains("ERROR", text);
    }

    [Fact]
    public async Task TheDiagnosis_HoldsLogStateAndInfo_AndTheConfigOnlyWhileConnected()
    {
        Log(LogSeverity.Warning, "slow");
        var co = New(() => "{\"config\":1}");
        co.Apply(Live(), fresh: true);

        Assert.Equal(["config.json", "info.txt", "log.txt", "state.txt"], await EntriesOf(co));

        co.Apply(Offline(), fresh: true);
        Assert.Equal(["info.txt", "log.txt"], await EntriesOf(co));
    }

    [Fact]
    public async Task TheDiagnosis_HoldsTheServicesLogFile_WhenTheServiceSendsIt_Redacted()
    {
        int asked = 0;
        var co = New(requestServiceLog: () =>
        {
            asked++;
            return Task.FromResult(new ServiceLogReading(ServiceLogOutcome.Received, "loop on anna-laptop started"));
        });
        co.Apply(Live(), fresh: true);

        Dictionary<string, string> zip = await ContentsOf(co, new DiagnosisRedactor("/home/anna", "anna", "anna-laptop"));

        Assert.Equal(1, asked);
        Assert.Equal("loop on <host> started", zip["service.log"]);
        Assert.Contains("Service log: service.log", zip["info.txt"]);
        Assert.False(co.IsDiagnosisBusy);
    }

    [Theory]
    [InlineData(ServiceLogOutcome.NotSupported, "older than this GUI")]
    [InlineData(ServiceLogOutcome.NoAnswer, "did not answer in time")]
    [InlineData(ServiceLogOutcome.NoFileLog, "writes no log file")]
    [InlineData(ServiceLogOutcome.Missing, "does not exist yet")]
    [InlineData(ServiceLogOutcome.Unreadable, "could not read")]
    [InlineData(ServiceLogOutcome.Unknown, "does not know")]
    public async Task WithoutTheServicesLogFile_InfoTxtSaysWhy(ServiceLogOutcome outcome, string why)
    {
        var co = New(requestServiceLog: () => Task.FromResult(new ServiceLogReading(outcome)));
        co.Apply(Live(), fresh: true);

        Dictionary<string, string> zip = await ContentsOf(co);

        Assert.DoesNotContain("service.log", zip.Keys);
        Assert.Contains(why, zip["info.txt"]);
    }

    [Fact]
    public async Task Offline_TheServiceIsNotAsked_AndInfoTxtSaysSo()
    {
        int asked = 0;
        var co = New(requestServiceLog: () => { asked++; return Task.FromResult(ServiceLogReading.NoAnswer); });
        co.Apply(Offline(), fresh: true);

        Dictionary<string, string> zip = await ContentsOf(co);

        Assert.Equal(0, asked);
        Assert.Contains("Service log: not included - not connected", zip["info.txt"]);
    }

    [Fact]
    public async Task WithUnreadableData_TheServiceIsStillAsked()
    {
        int asked = 0;
        var co = New(requestServiceLog: () => { asked++; return Task.FromResult(ServiceLogReading.NoAnswer); });
        co.Apply(MonitorSnapshot.Unavailable("unreadable", ConnectionProblem.UnreadableData), fresh: true);

        Dictionary<string, string> zip = await ContentsOf(co);

        Assert.Equal(1, asked);
        Assert.Contains("did not answer", zip["info.txt"]);
    }

    [Fact]
    public async Task WhileTheServiceIsAsked_TheDiagnosisIsBusy()
    {
        var answer = new TaskCompletionSource<ServiceLogReading>();
        var co = New(requestServiceLog: () => answer.Task);
        co.Apply(Live(), fresh: true);
        using var zip = new MemoryStream();

        Task writing = co.WriteDiagnosisAsync(zip, new DiagnosisRedactor(null, (string?)null, null));

        Assert.True(co.IsDiagnosisBusy);
        Assert.False(co.DiagnosisFailed);
        Assert.NotEmpty(co.DiagnosisResult);
        answer.SetResult(ServiceLogReading.NoAnswer);
        await writing;
        Assert.False(co.IsDiagnosisBusy);
    }

    private static async Task<List<string>> EntriesOf(LogController co) => (await ContentsOf(co)).Keys.Order().ToList();

    private static async Task<Dictionary<string, string>> ContentsOf(LogController co, DiagnosisRedactor? redactor = null)
    {
        using var zip = new MemoryStream();
        await co.WriteDiagnosisAsync(zip, redactor ?? new DiagnosisRedactor(null, (string?)null, null));
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        return archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open());
            return reader.ReadToEnd();
        });
    }
}
