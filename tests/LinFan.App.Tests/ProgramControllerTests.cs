// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.App.Tests;

public sealed class ProgramControllerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "linfan-programtest-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new();
    private readonly List<int> _sent = new();
    private readonly FakeAutostart _autostart = new();
    private bool _sendWorks = true;

    private ProgramController New() => new(
        v => { _sent.Add(v); return Task.FromResult(_sendWorks); }, _autostart,
        new UiSettingsStore(Path.Combine(_dir, "ui.json")), Path.Combine(_dir, "logs", "gui.log"), _clock, post: a => a());

    private static MonitorSnapshot Snapshot(double? limit = 90, double hottest = 50, bool dryRun = false,
        FailSafeState? failSafe = FailSafeState.None, string? configPath = null, string? logPath = null,
        CpuThermal? cpu = null, double? max = 105) =>
        new("ok", [new SensorReading("t", "CPU", SensorKind.Temperature, "°C", hottest)], [], AppConfig.Empty,
            Connected: true, DryRun: dryRun, FailSafe: failSafe, FailSafeTempC: limit,
            ServiceConfigPath: configPath, ServiceLogPath: logPath, Cpu: cpu, FailSafeMaxC: max);

    private static MonitorSnapshot Offline() => MonitorSnapshot.Unavailable("offline", ConnectionProblem.Unreachable);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // --- The limit --------------------------------------------------------------------------------------------------

    [Fact]
    public void TheSliderShowsWhatTheServiceRunsWith()
    {
        var co = New();
        co.Apply(Snapshot(limit: 85), fresh: true);

        Assert.Equal(85, co.Limit);
        Assert.Equal("85 °C", co.LimitText);
        Assert.True(co.CanEditLimit);
        Assert.Empty(_sent);
    }

    [Fact]
    public void TheSliderIsLocked_Offline_InADryRun_AndWithAServiceThatDoesNotReportTheLimit()
    {
        var co = New();
        co.Apply(Offline(), fresh: true);
        Assert.Equal("Der Dienst ist nicht erreichbar.", co.LimitLockReason);

        co.Apply(Snapshot(dryRun: true), fresh: true);
        Assert.Equal("Im Dry-Run regelt der Dienst keine Lüfter.", co.LimitLockReason);

        co.Apply(Snapshot(limit: null), fresh: true);
        Assert.Equal("Der Dienst ist älter als dieses Fenster und kennt die Einstellung noch nicht.", co.LimitLockReason);
        Assert.False(co.CanEditLimit);
    }

    [Fact]
    public void AMove_GoesOutOnceTheSliderRests_OnlyTheLastValue()
    {
        var co = New();
        co.Apply(Snapshot(), fresh: true);

        co.Limit = 88;
        _clock.Advance(TimeSpan.FromMilliseconds(200));
        co.Limit = 84;
        Assert.Empty(_sent);
        _clock.Advance(ProgramController.SendDelay);

        Assert.Equal([84], _sent);
    }

    [Fact]
    public void ASentLimit_StaysUntilTheServiceReportsIt()
    {
        var co = New();
        co.Apply(Snapshot(), fresh: true);
        co.Limit = 80;
        _clock.Advance(ProgramController.SendDelay);

        co.Apply(Snapshot(limit: 90), fresh: true); // not taken over yet
        Assert.Equal(80, co.Limit);
        Assert.Equal("80 °C", co.LimitText);

        co.Apply(Snapshot(limit: 80), fresh: true);
        co.Apply(Snapshot(limit: 80), fresh: true);
        Assert.Equal(80, co.Limit);
    }

    [Fact]
    public void ALimitTheServiceDoesNotTakeOver_GoesBackAfterSomeTicks_ButOnlyFreshOnesCount()
    {
        var co = New();
        MonitorSnapshot same = Snapshot();
        co.Apply(same, fresh: true);
        co.Limit = 80;
        _clock.Advance(ProgramController.SendDelay);

        for (int i = 0; i < ProgramController.ConfirmTicks; i++)
            co.Apply(same, fresh: false);
        Assert.Equal(80, co.Limit);

        for (int i = 0; i < ProgramController.ConfirmTicks; i++)
            co.Apply(Snapshot(), fresh: true);
        Assert.Equal(90, co.Limit);
    }

    [Fact]
    public void ASendThatDoesNotGoOut_GoesBackAtOnce()
    {
        _sendWorks = false;
        var co = New();
        co.Apply(Snapshot(), fresh: true);
        co.Limit = 80;
        _clock.Advance(ProgramController.SendDelay);

        Assert.Equal(90, co.Limit);
    }

    [Fact]
    public void ALimitOutsideTheSlidersRange_IsShownAsItIs_AndOnlyAMoveChangesIt()
    {
        var co = New();
        co.Apply(Snapshot(limit: 50), fresh: true); // the sanitizer accepts 40 °C, the slider starts at 60

        Assert.Equal(60, co.Limit);
        Assert.Equal("50 °C", co.LimitText);
        co.Apply(Snapshot(limit: 50), fresh: true);
        _clock.Advance(ProgramController.SendDelay);
        Assert.Empty(_sent);

        co.Limit = 61; // the user moves it, and back to the end
        co.Limit = 60;
        _clock.Advance(ProgramController.SendDelay);
        Assert.Equal([60], _sent);
    }

    [Fact]
    public void AnUnknownLimit_IsNotGuessed()
    {
        var co = New();
        co.Apply(Snapshot(limit: null, hottest: 52), fresh: true);

        Assert.Equal("–", co.LimitText);
        Assert.Equal("", co.HottestText);
        Assert.False(co.ShowWarning);
        Assert.False(co.ResetLimitCommand.CanExecute(null));
    }

    [Fact]
    public void Reset_SendsTheDefault_AndIsOnlyOfferedAwayFromIt()
    {
        var co = New();
        co.Apply(Snapshot(), fresh: true);
        Assert.False(co.ResetLimitCommand.CanExecute(null));

        co.Apply(Snapshot(limit: 80), fresh: true);
        Assert.True(co.ResetLimitCommand.CanExecute(null));
        co.ResetLimitCommand.Execute(null);
        _clock.Advance(ProgramController.SendDelay);

        Assert.Equal([AppConfig.DefaultFailSafeTempC], _sent.Select(v => (double)v));
    }

    [Fact]
    public void Reset_SendsTheSuggestionForTheCpu_AndNamesIt()
    {
        var co = New();
        var ryzen = new CpuThermal("AMD Ryzen 9 7950X 16-Core Processor", 95);
        co.Apply(Snapshot(limit: 90, cpu: ryzen), fresh: true);

        Assert.Equal(98, co.SuggestedLimitC);
        Assert.Equal("Vorschlag (98 °C)", co.SuggestedLimitText);
        Assert.Equal("Vorschlag für „AMD Ryzen 9 7950X 16-Core Processor“: 98 °C, 3 °C über ihrer Drosselgrenze (95 °C). "
            + "Bis dahin bremst sich die CPU selbst. Die Grenze gilt für jeden Sensor, auch Grafikkarte und SSD.", co.SuggestionText);
        Assert.True(co.ResetLimitCommand.CanExecute(null));
        co.ResetLimitCommand.Execute(null);
        _clock.Advance(ProgramController.SendDelay);
        Assert.Equal([98], _sent);
    }

    [Fact]
    public void TheSlidersEnd_IsWhatTheServiceAccepts_AndLoweringItSendsNothing()
    {
        var co = New();
        co.Apply(Snapshot(limit: 103), fresh: true);
        Assert.Equal(105, co.MaxLimit);
        Assert.Equal(103, co.Limit);

        // An older service (no range reported) takes 100 at most; its hand-written 103 is shown, not sent.
        co.Apply(Snapshot(limit: 103, max: null, cpu: new CpuThermal("Intel(R) Core(TM) i7-13700K", 100)), fresh: true);
        Assert.Equal(100, co.MaxLimit);
        Assert.Equal(100, co.Limit);
        Assert.Equal("103 °C", co.LimitText);
        Assert.Equal(100, co.SuggestedLimitC);
        _clock.Advance(ProgramController.SendDelay);
        Assert.Empty(_sent);
    }

    [Fact]
    public void ALimitAtTheThrottlePoint_IsWarnedAbout()
    {
        var co = New();
        co.Apply(Snapshot(limit: 95, hottest: 40, cpu: new CpuThermal("AMD Ryzen 7 7700X", 95)), fresh: true);
        Assert.Equal("Nicht über der Drosselgrenze der CPU (95 °C). Unter Last läuft sie regelmäßig dort - der Fail-Safe kann "
            + "dann bei normaler Arbeit auslösen.", co.WarningText);

        co.Apply(Snapshot(limit: 96, hottest: 40, cpu: new CpuThermal("AMD Ryzen 7 7700X", 95)), fresh: true);
        Assert.False(co.ShowWarning);
    }

    [Fact]
    public void AnUnknownCpu_SuggestsTheDefault()
    {
        var co = New();
        co.Apply(Snapshot(cpu: new CpuThermal("AMD Ryzen AI 7 PRO 350", null)), fresh: true);
        Assert.Equal(90, co.SuggestedLimitC);
        Assert.Equal("Für „AMD Ryzen AI 7 PRO 350“ ist keine Drosselgrenze bekannt. Vorschlag ist der Standard von 90 °C.",
            co.SuggestionText);

        co.Apply(Snapshot(), fresh: true);
        Assert.Equal("CPU nicht erkannt. Vorschlag ist der Standard von 90 °C.", co.SuggestionText);
    }

    [Fact]
    public void TheNotices_NameTheHottestSensor_AndWarnBelowTheTemplatesOrWhenClose()
    {
        var co = New();
        co.Apply(Snapshot(limit: 90, hottest: 52), fresh: true);
        Assert.Equal("Gerade am wärmsten: „CPU“ mit 52 °C. Bis zum Fail-Safe fehlen noch 38 °C.", co.HottestText);
        Assert.False(co.ShowWarning);

        co.Apply(Snapshot(limit: 80, hottest: 52), fresh: true);
        Assert.Equal(86, ProgramController.TemplatesFullSpeedC);
        Assert.StartsWith("So früh greift der Fail-Safe", co.WarningText);

        co.Apply(Snapshot(limit: 90, hottest: 84), fresh: true);
        Assert.Equal("Nur noch 6 °C bis zur Grenze. Schon bei normaler Last kann der Fail-Safe auslösen.", co.WarningText);

        co.Apply(Snapshot(limit: 80, hottest: 84), fresh: true); // picked below, before the service's next tick
        Assert.Equal("Die Grenze liegt unter der aktuellen Temperatur. Der Fail-Safe greift sofort und übergibt alle Lüfter an die Hardware.", co.WarningText);

        co.Apply(Snapshot(limit: 90, hottest: 93, failSafe: FailSafeState.OverTemperature), fresh: true);
        Assert.StartsWith("Der Fail-Safe ist gerade aktiv.", co.WarningText);

        co.Apply(Snapshot(limit: 90, hottest: 93, failSafe: FailSafeState.OverTemperature, dryRun: true), fresh: true);
        Assert.DoesNotContain("gerade aktiv", co.WarningText); // a dry run takes no fan over
    }

    // --- Autostart --------------------------------------------------------------------------------------------------

    [Fact]
    public void TheSwitches_WriteTheEntry_AndShowWhatIsThereAfterwards()
    {
        var co = New();
        Assert.False(co.AutostartEnabled);

        co.AutostartEnabled = true;
        co.AutostartMinimized = true;
        Assert.Equal(new AutostartState(true, true), _autostart.State);

        _autostart.FailWrites = true;
        co.AutostartEnabled = false;
        Assert.True(co.AutostartFailed);
        Assert.True(co.AutostartEnabled); // the entry is still there
    }

    [Fact]
    public void TheFirstStart_TurnsItOnWhereTheInstallerUsedTo_Once()
    {
        _autostart.OnByDefault = true;
        var co = New();
        co.SeedAutostart();
        Assert.Equal(new AutostartState(true, true), _autostart.State);
        Assert.True(co.AutostartEnabled);

        co.AutostartEnabled = false;
        New().SeedAutostart();
        Assert.False(_autostart.State.Enabled);
    }

    [Fact]
    public void ASettingsFileThatCannotBeRead_DoesNotSeedAgain()
    {
        _autostart.OnByDefault = true;
        var co = New();
        co.SeedAutostart();
        co.AutostartEnabled = false;
        int writes = _autostart.Writes.Count;

        // Held exclusively, as a virus scanner might: the seed in it cannot be read, so it is not assumed missing.
        string path = Path.Combine(_dir, "ui.json");
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            New().SeedAutostart();

        Assert.Equal(writes, _autostart.Writes.Count);
        Assert.False(_autostart.State.Enabled);
    }

    [Fact]
    public void TheFirstStart_LeavesItOffWhereItWasNeverOn()
    {
        var co = New();
        co.SeedAutostart();
        Assert.Empty(_autostart.Writes);
    }

    // --- Locations --------------------------------------------------------------------------------------------------

    [Fact]
    public void TheLocations_AddTheServicesFiles_OnceItReportsThem()
    {
        var co = New();
        Assert.DoesNotContain(co.Paths, r => r.Path == "/etc/linfan/config.json");

        co.Apply(Snapshot(configPath: "/etc/linfan/config.json", logPath: "/etc/linfan/logs/linfan.log"), fresh: true);

        Assert.Contains(co.Paths, r => r.Label == "Dienst-Konfiguration" && r.Path == "/etc/linfan/config.json");
        Assert.Contains(co.Paths, r => r.Label == "Protokoll (Dienst)" && r.Path == "/etc/linfan/logs/linfan.log");
        Assert.Contains(co.Paths, r => r.Label == "Einstellungen" && r.Path == Path.Combine(_dir, "ui.json"));
    }

    [Fact]
    public async Task Open_OpensTheFolderAFileLiesIn_OnceItExists()
    {
        string? opened = null;
        string logs = Path.Combine(_dir, "logs");
        var row = new ProgramPathRow("Program.PathGuiLog", Path.Combine(logs, "gui.log"), isFolder: false,
            isCommand: false, p => { opened = p; return Task.FromResult(true); }, _clock);

        await row.OpenCommand.ExecuteAsync(null);
        Assert.Null(opened);

        Directory.CreateDirectory(logs);
        await row.OpenCommand.ExecuteAsync(null);
        Assert.Equal(logs, opened);
    }

    [Fact]
    public void Copied_ShowsForAWhile()
    {
        var row = new ProgramPathRow("Program.PathJournal", "journalctl -u linfan-daemon", isFolder: false,
            isCommand: true, _ => Task.FromResult(true), _clock);
        Assert.True(row.IsCommand);

        row.MarkCopied();
        Assert.Equal("Kopiert", row.CopyTooltip);
        _clock.Advance(ProgramPathRow.CopiedFeedback);
        Assert.Equal("Befehl kopieren", row.CopyTooltip);
    }
}
