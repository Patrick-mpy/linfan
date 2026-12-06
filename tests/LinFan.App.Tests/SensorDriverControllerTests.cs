// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using Xunit;

namespace LinFan.App.Tests;

public sealed class SensorDriverControllerTests : IDisposable
{
    private static readonly string[] Command = ["/opt/linfan/LinFan.Daemon", "load-driver"];

    /// <summary>A loader that records what it was asked to run and ends each run when the test says so.</summary>
    private sealed class FakeLoader : ISensorDriverLoader
    {
        private TaskCompletionSource<SensorDriverLoadResult> _run = new();

        public bool IsAvailable { get; set; } = true;

        public List<IReadOnlyList<string>> Runs { get; } = new();

        public Task<SensorDriverLoadResult> LoadAsync(IReadOnlyList<string> command)
        {
            Runs.Add(command);
            return _run.Task;
        }

        public void End(int? exitCode, string output = "", string error = "")
        {
            TaskCompletionSource<SensorDriverLoadResult> run = _run;
            _run = new TaskCompletionSource<SensorDriverLoadResult>();
            run.SetResult(new SensorDriverLoadResult(exitCode, output, error));
        }
    }

    private static MonitorSnapshot Snapshot(SensorDriverReading? hint, bool connected = true) =>
        new("ok", [], [], AppConfig.Empty, Connected: connected, SensorDriver: hint);

    private static SensorDriverReading NotLoaded(IReadOnlyList<string>? command = null) =>
        new(SensorDriverProblem.NotLoaded, null, command ?? Command.ToList());

    private static (SensorDriverController Ctrl, FakeLoader Loader) Create(bool pkexec = true)
    {
        var loader = new FakeLoader { IsAvailable = pkexec };
        return (new SensorDriverController(loader), loader);
    }

    /// <summary>Starts a load and ends it with <paramref name="exitCode"/>.</summary>
    private static async Task LoadAndEnd(SensorDriverController ctrl, FakeLoader loader, int? exitCode,
        string output = "", string error = "")
    {
        Task run = ctrl.LoadCommand.ExecuteAsync(null);
        loader.End(exitCode, output, error);
        await run;
    }

    [Fact]
    public void WithoutAHint_TheCardIsHidden()
    {
        var (ctrl, _) = Create();
        ctrl.Apply(Snapshot(null));

        Assert.False(ctrl.IsVisible);
        Assert.False(ctrl.ShowLoadButton);
        Assert.Equal("", ctrl.ManualCommand);
    }

    [Fact]
    public void NotLoaded_OffersTheLoad_AndTheCommandForATerminal()
    {
        var (ctrl, _) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));

        Assert.True(ctrl.IsVisible);
        Assert.True(ctrl.ShowLoadButton);
        Assert.True(ctrl.LoadCommand.CanExecute(null));
        Assert.Equal("sudo /opt/linfan/LinFan.Daemon load-driver", ctrl.ManualCommand);
        Assert.Equal(Localizer.Instance["SensorDriver.NotLoadedText"], ctrl.Text);
        Assert.True(ctrl.ShowText);
        Assert.False(ctrl.HasRiskText);
        // With a password prompt at hand the terminal is the second way, collapsed.
        Assert.False(ctrl.ShowCommandDirect);
        Assert.True(ctrl.ShowCommandBehindExpander);
        Assert.False(ctrl.ShowRetryButton);
        Assert.True(ctrl.IsWarning);
        Assert.False(ctrl.IsInfo);
        Assert.False(ctrl.IsSuccess);
    }

    [Fact]
    public void WithoutPkexec_OnlyTheCommandForATerminalIsOffered()
    {
        var (ctrl, _) = Create(pkexec: false);
        ctrl.Apply(Snapshot(NotLoaded()));

        Assert.True(ctrl.IsVisible);
        Assert.False(ctrl.ShowLoadButton);
        Assert.False(ctrl.LoadCommand.CanExecute(null));
        Assert.True(ctrl.HasManualCommand);
        Assert.True(ctrl.ShowCommandDirect);
        Assert.False(ctrl.ShowCommandBehindExpander);
    }

    [Fact]
    public void NotLoaded_WithoutACommand_ExplainsButOffersNothing()
    {
        var (ctrl, _) = Create();
        ctrl.Apply(Snapshot(new SensorDriverReading(SensorDriverProblem.NotLoaded, null, null)));

        Assert.True(ctrl.IsVisible);
        Assert.False(ctrl.ShowLoadButton);
        Assert.False(ctrl.HasManualCommand);
    }

    /// <summary>The command runs as root: one that is not the daemon's load-driver by absolute path is not offered.</summary>
    [Theory]
    [InlineData("load-driver")]
    [InlineData("LinFan.Daemon", "load-driver")]
    [InlineData("/opt/linfan/LinFan.Daemon", "run")]
    [InlineData("/bin/sh", "-c", "rm -rf /", "load-driver")]
    [InlineData("/bin/sh", "-c", "load-driver")]
    [InlineData("/usr/bin/dotnet", "/opt/linfan/LinFan.Daemon", "load-driver")]
    [InlineData("/opt/linfan/LinFan.Daemon", "", "load-driver")]
    [InlineData("/opt/linfan/LinFan.Daemon\u001b[2J", "load-driver")]
    [InlineData("/usr/bin/rm", "/opt/linfan/LinFan.Daemon.dll", "load-driver")]    // not dotnet: would delete the daemon
    [InlineData("/opt/linfan/LinFan.App", "load-driver")]                        // installed, but not the daemon
    [InlineData("/home/me/linfan/bin/LinFan.Daemon", "load-driver")]            // a development build: the user can change it
    [InlineData("/opt/linfan/../../home/me/x", "load-driver")]
    [InlineData("/home/me/dotnet", "/opt/linfan/LinFan.Daemon.dll", "load-driver")]
    [InlineData("/opt/x/dotnet", "/opt/linfan/LinFan.Daemon.dll", "load-driver")]
    public void ACommandThatIsNotTheDaemonsLoadDriver_IsNotOffered(params string[] command)
    {
        var (ctrl, _) = Create();
        ctrl.Apply(Snapshot(NotLoaded(command)));

        Assert.True(ctrl.IsVisible);
        Assert.False(ctrl.ShowLoadButton);
        Assert.False(ctrl.HasManualCommand);
    }

    [Fact]
    public void AFrameworkDependentDaemonsCommand_IsOffered()
    {
        var (ctrl, _) = Create();
        ctrl.Apply(Snapshot(NotLoaded(["/usr/bin/dotnet", "/opt/linfan/LinFan.Daemon.dll", "load-driver"])));

        Assert.True(ctrl.ShowLoadButton);
        Assert.Equal("sudo /usr/bin/dotnet /opt/linfan/LinFan.Daemon.dll load-driver", ctrl.ManualCommand);
    }

    [Fact]
    public async Task TheLoader_RefusesACommandThatIsNotAllowed()
    {
        // The check sits at the step that gets root, not only at the button.
        SensorDriverLoadResult result = await new PkexecSensorDriverLoader()
            .LoadAsync(["/usr/bin/rm", "/opt/linfan/LinFan.Daemon.dll", "load-driver"]);

        Assert.Null(result.ExitCode);
    }

    [Fact]
    public void LoadedWithoutChip_ExplainsTheConflictAndItsRisk_WithoutAnOffer()
    {
        var (ctrl, _) = Create();
        ctrl.Apply(Snapshot(new SensorDriverReading(SensorDriverProblem.LoadedWithoutChip, "it87", Command.ToList())));

        Assert.True(ctrl.IsVisible);
        Assert.Equal(Localizer.Instance["SensorDriver.WithoutChipText"], ctrl.Text);
        Assert.Equal(Localizer.Instance.Format("SensorDriver.DriverTooltip", "it87"), ctrl.TextTooltip); // the name only there
        Assert.DoesNotContain("it87", ctrl.Text);
        Assert.True(ctrl.HasRiskText);
        Assert.DoesNotContain("ignore_resource_conflict", ctrl.RiskText);
        Assert.Contains("ignore_resource_conflict=1", ctrl.RiskTooltip);
        Assert.False(ctrl.ShowLoadButton);
        Assert.False(ctrl.ShowRetryButton);
        Assert.False(ctrl.HasManualCommand);
        Assert.True(ctrl.IsInfo); // nothing to do here
        Assert.False(ctrl.IsWarning);
    }

    [Fact]
    public void LoadedWithoutChip_WithoutADriverName_HasTheSameText_AndNoTooltip()
    {
        var (ctrl, _) = Create();
        ctrl.Apply(Snapshot(new SensorDriverReading(SensorDriverProblem.LoadedWithoutChip, null, null)));

        Assert.Equal(Localizer.Instance["SensorDriver.WithoutChipText"], ctrl.Text);
        Assert.Null(ctrl.TextTooltip);
    }

    [Fact]
    public void AnUnknownCause_ShowsTheGenericText_AndOffersNothing()
    {
        var (ctrl, _) = Create();
        ctrl.Apply(Snapshot(new SensorDriverReading(null, null, Command.ToList())));

        Assert.True(ctrl.IsVisible);
        Assert.Equal(Localizer.Instance["SensorDriver.UnknownText"], ctrl.Text);
        Assert.False(ctrl.ShowLoadButton);
        Assert.False(ctrl.HasManualCommand);
        Assert.False(ctrl.HasRiskText);
        Assert.True(ctrl.IsInfo);
    }

    [Fact]
    public async Task Load_RunsTheCommandAsSent_AndShowsProgress()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));

        Task run = ctrl.LoadCommand.ExecuteAsync(null);

        Assert.Equal(Command, Assert.Single(loader.Runs));
        Assert.True(ctrl.IsRunning);
        Assert.False(ctrl.ShowLoadButton);
        Assert.False(ctrl.LoadCommand.CanExecute(null));
        Assert.False(ctrl.ShowResult);
        Assert.False(ctrl.ShowCommandBehindExpander);

        loader.End(0);
        await run;

        Assert.False(ctrl.IsRunning);
        Assert.True(ctrl.ShowResult);
        Assert.Equal(SensorDriverResult.Loaded, ctrl.Result);
        Assert.False(ctrl.ResultFailed);
        Assert.Equal(Localizer.Instance["SensorDriver.ResultLoaded"], ctrl.ResultText);
        Assert.False(ctrl.HasResultOutput);
        Assert.True(ctrl.IsSuccess);
        Assert.False(ctrl.IsWarning);
        Assert.False(ctrl.IsInfo);
        Assert.Equal(0, ctrl.ChipsFound); // not before the daemon's rescan drops the hint
    }

    [Fact]
    public async Task NoChip_FailsWithWhatEachDriverSaid_AndTheOutOfTreeHint()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));

        await LoadAndEnd(ctrl, loader, 4, output: "trying nct6775\n",
            error: "No driver found a chip.\nGigabyte IT8688E: frankcrawford/it87\n");

        Assert.Equal(SensorDriverResult.NoChip, ctrl.Result);
        Assert.True(ctrl.ResultFailed);
        Assert.Equal("Exit-Code 4\ntrying nct6775\nNo driver found a chip.\nGigabyte IT8688E: frankcrawford/it87", ctrl.ResultOutput);
        // The result says it all: no explanation, no main button, no terminal - "Try again" instead, in the info style.
        Assert.False(ctrl.ShowText);
        Assert.False(ctrl.ShowLoadButton);
        Assert.True(ctrl.ShowRetryButton);
        Assert.True(ctrl.LoadCommand.CanExecute(null));
        Assert.False(ctrl.ShowCommandDirect);
        Assert.False(ctrl.ShowCommandBehindExpander);
        Assert.True(ctrl.IsInfo);
        Assert.False(ctrl.IsWarning);
    }

    [Fact]
    public async Task TryAgain_RunsTheLoadOnceMore_AndASuccessEndsTheGivingUp()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));
        await LoadAndEnd(ctrl, loader, 4);

        await LoadAndEnd(ctrl, loader, 0);

        Assert.Equal(2, loader.Runs.Count);
        Assert.Equal(SensorDriverResult.Loaded, ctrl.Result);
        Assert.True(ctrl.ShowText);
        Assert.False(ctrl.ShowRetryButton);
    }

    [Fact]
    public async Task AResourceConflict_IsExplained()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));

        await LoadAndEnd(ctrl, loader, 5, output: "it87: no matching chip (Device or resource busy).\n", error: "");

        Assert.Equal(SensorDriverResult.Conflict, ctrl.Result);
        Assert.True(ctrl.ResultFailed);
        Assert.Equal(Localizer.Instance["SensorDriver.ResultConflict"], ctrl.ResultText);
        Assert.False(ctrl.ShowText);
        Assert.False(ctrl.ShowLoadButton);
        Assert.True(ctrl.ShowRetryButton);
        Assert.True(ctrl.IsInfo);
    }

    [Fact]
    public async Task ADismissedPrompt_IsNeutral_WithoutOutput()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));

        await LoadAndEnd(ctrl, loader, 126, error: "Error executing command as another user: Request dismissed");

        Assert.Equal(SensorDriverResult.Dismissed, ctrl.Result);
        Assert.False(ctrl.ResultFailed);
        Assert.False(ctrl.HasResultOutput);
        Assert.Equal(Localizer.Instance["SensorDriver.ResultDismissed"], ctrl.ResultText);
        Assert.True(ctrl.ShowLoadButton); // the offer stands
        Assert.True(ctrl.IsWarning);
    }

    [Fact]
    public async Task FailedAuthentication_IsAFailure_WithOutput()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));

        await LoadAndEnd(ctrl, loader, 127, error: "Error executing command as another user: Not authorized");

        Assert.Equal(SensorDriverResult.AuthFailed, ctrl.Result);
        Assert.True(ctrl.ResultFailed);
        Assert.Contains("Not authorized", ctrl.ResultOutput);
        Assert.True(ctrl.ShowLoadButton);
        Assert.True(ctrl.ShowCommandBehindExpander);
    }

    [Fact]
    public async Task AnyOtherExitCode_IsAFailure_NamingTheCode_WithBothStreams()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));

        await LoadAndEnd(ctrl, loader, 1, output: "out\u001b[31m", error: "load-driver needs root rights");

        Assert.Equal(SensorDriverResult.Failed, ctrl.Result);
        Assert.True(ctrl.ResultFailed);
        Assert.Equal(Localizer.Instance["SensorDriver.ResultFailed"], ctrl.ResultText);
        Assert.DoesNotContain("1", ctrl.ResultText); // the code is a detail
        // The escape character is stripped; the code leads the details.
        Assert.Equal("Exit-Code 1\nout[31m\nload-driver needs root rights", ctrl.ResultOutput);
    }

    [Fact]
    public async Task AProcessThatDidNotStart_IsAFailure()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));

        await LoadAndEnd(ctrl, loader, null, error: "No such file or directory");

        Assert.Equal(SensorDriverResult.Failed, ctrl.Result);
        Assert.Equal(Localizer.Instance["SensorDriver.ResultNotStarted"], ctrl.ResultText);
        Assert.Equal("No such file or directory", ctrl.ResultOutput);
        // The text points to the terminal command - so it is in the open now.
        Assert.True(ctrl.ShowCommandDirect);
        Assert.False(ctrl.ShowCommandBehindExpander);
    }

    [Fact]
    public async Task WhenTheHintGoes_TheCardHides_AndForgetsTheResult()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));
        await LoadAndEnd(ctrl, loader, 0);
        Assert.True(ctrl.ShowResult);

        ctrl.Apply(Snapshot(null)); // the daemon's rescan found the chip

        Assert.False(ctrl.IsVisible);
        Assert.False(ctrl.ShowResult);
        Assert.Equal(SensorDriverResult.None, ctrl.Result);
        Assert.Equal(1, ctrl.ChipsFound);

        ctrl.Apply(Snapshot(NotLoaded())); // back later: a fresh card
        Assert.True(ctrl.IsVisible);
        Assert.False(ctrl.ShowResult);
    }

    [Fact]
    public async Task TheSameHintInANewSnapshot_KeepsTheResult()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));
        await LoadAndEnd(ctrl, loader, 126);

        ctrl.Apply(Snapshot(NotLoaded())); // a new list instance with the same command

        Assert.Equal(SensorDriverResult.Dismissed, ctrl.Result);
    }

    [Fact]
    public void Offline_TheCardHides()
    {
        var (ctrl, _) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));

        ctrl.Apply(Snapshot(NotLoaded(), connected: false));

        Assert.False(ctrl.IsVisible);
    }

    [Fact]
    public async Task GoingOfflineAfterALoad_FindsNoChip()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));
        await LoadAndEnd(ctrl, loader, 0);

        ctrl.Apply(Snapshot(NotLoaded(), connected: false));

        Assert.Equal(0, ctrl.ChipsFound);
    }

    [Fact]
    public async Task AHintThatWentWhileLoading_LeavesNoResultBehind()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));

        Task run = ctrl.LoadCommand.ExecuteAsync(null);
        ctrl.Apply(Snapshot(null));
        loader.End(0);
        await run;

        Assert.Equal(SensorDriverResult.None, ctrl.Result);
        Assert.False(ctrl.ShowResult);
    }

    // The UI settings files of this test; deleted with it.
    private readonly List<string> _settingsFiles = [];

    public void Dispose()
    {
        foreach (string path in _settingsFiles)
            File.Delete(path);
    }

    private UiSettingsStore NewStore()
    {
        string path = Path.Combine(Path.GetTempPath(), "linfan-tests", $"ui-{Guid.NewGuid():N}.json");
        _settingsFiles.Add(path);
        return new UiSettingsStore(path);
    }

    private static SensorDriverController WithStore(UiSettingsStore store, FakeLoader? loader = null) =>
        new(loader ?? new FakeLoader(), store: store);

    private static SensorDriverReading WithoutChip(string? driver) => new(SensorDriverProblem.LoadedWithoutChip, driver, null);

    [Fact]
    public async Task EveryHint_CanBeHidden_ButNotWhileALoadRuns_NorAfterOneBoundTheChip()
    {
        var (ctrl, loader) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));
        Assert.True(ctrl.CanDismiss); // next to "Load driver": the text says it may be skipped
        Assert.True(ctrl.DismissCommand.CanExecute(null));

        Task run = ctrl.LoadCommand.ExecuteAsync(null);
        Assert.False(ctrl.CanDismiss);
        Assert.False(ctrl.DismissCommand.CanExecute(null));
        loader.End(SensorDriverController.ExitNoChip);
        await run;
        Assert.True(ctrl.CanDismiss);

        await LoadAndEnd(ctrl, loader, 0);
        Assert.False(ctrl.CanDismiss); // the card goes by itself with the next rescan

        var (offerless, _) = Create(pkexec: false);
        offerless.Apply(Snapshot(new SensorDriverReading(null, null, null)));
        Assert.True(offerless.CanDismiss); // nothing on offer at all
    }

    [Fact]
    public void Hiding_KeepsTheHintReported_ButNotTheCard_AndIsRemembered()
    {
        UiSettingsStore store = NewStore();
        SensorDriverController ctrl = WithStore(store);
        ctrl.Apply(Snapshot(WithoutChip("nct6775")));
        Assert.True(ctrl.ShowCard);

        ctrl.DismissCommand.Execute(null);

        Assert.True(ctrl.IsVisible);
        Assert.True(ctrl.IsDismissed);
        Assert.False(ctrl.ShowCard);
        Assert.True(ctrl.ShowHiddenNote);

        SensorDriverController next = WithStore(store); // the next start: the same hint stays hidden
        next.Apply(Snapshot(WithoutChip("nct6775")));
        Assert.False(next.ShowCard);
        Assert.True(next.ShowHiddenNote);
    }

    [Fact]
    public async Task ANotLoadedHint_HiddenAfterNoChip_StaysHiddenAfterARestart()
    {
        UiSettingsStore store = NewStore();
        var loader = new FakeLoader();
        SensorDriverController ctrl = WithStore(store, loader);
        ctrl.Apply(Snapshot(NotLoaded()));
        await LoadAndEnd(ctrl, loader, SensorDriverController.ExitNoChip);
        ctrl.DismissCommand.Execute(null);

        SensorDriverController next = WithStore(store);
        next.Apply(Snapshot(NotLoaded()));

        Assert.True(next.IsDismissed);
        Assert.False(next.ShowCard);
        Assert.False(next.NeedsSetup);
    }

    [Theory]
    [InlineData("it87")]
    [InlineData(null)]
    public void AnotherHint_ShowsAgain(string? otherDriver)
    {
        SensorDriverController ctrl = WithStore(NewStore());
        ctrl.Apply(Snapshot(WithoutChip("nct6775")));
        ctrl.DismissCommand.Execute(null);

        ctrl.Apply(Snapshot(WithoutChip(otherDriver)));
        Assert.False(ctrl.IsDismissed);
        Assert.True(ctrl.ShowCard);

        ctrl.Apply(Snapshot(NotLoaded()));
        Assert.True(ctrl.ShowCard);
    }

    /// <summary>Every NotLoaded hint has one key - it names no driver.</summary>
    [Fact]
    public void EveryNotLoadedHint_SharesOneKey() =>
        Assert.Equal(SensorDriverController.HintKey(NotLoaded()),
            SensorDriverController.HintKey(NotLoaded(["/usr/bin/dotnet", "/opt/linfan/LinFan.Daemon.dll", "load-driver"])));

    [Fact]
    public void Hiding_ShowsAToast_WhoseUndoBringsTheCardBack()
    {
        UiSettingsStore store = NewStore();
        SensorDriverController ctrl = WithStore(store);
        ctrl.Apply(Snapshot(NotLoaded()));

        ctrl.DismissCommand.Execute(null);

        Assert.Equal(Localizer.Instance["SensorDriver.HiddenToast"], ctrl.Status.Text);
        Assert.True(ctrl.Status.HasAction);
        ctrl.Status.ActionCommand!.Execute(null);

        Assert.True(ctrl.ShowCard);
        Assert.Equal("", ctrl.Status.Text);
        Assert.Null(store.Load().DismissedSensorDriverHint);
    }

    [Fact]
    public void ShowAgain_BringsTheCardBack_AndForgetsTheHiding()
    {
        UiSettingsStore store = NewStore();
        SensorDriverController ctrl = WithStore(store);
        ctrl.Apply(Snapshot(WithoutChip("nct6775")));
        ctrl.DismissCommand.Execute(null);

        ctrl.ShowAgainCommand.Execute(null);

        Assert.True(ctrl.ShowCard);
        Assert.False(ctrl.ShowHiddenNote);
        Assert.Null(store.Load().DismissedSensorDriverHint);
    }

    [Fact]
    public void Hiding_KeepsTheOtherUiSettings()
    {
        UiSettingsStore store = NewStore();
        store.Save(new UiSettings { Theme = ThemeChoice.Terminal, DismissedUpdateVersion = "1.2.3" });
        SensorDriverController ctrl = WithStore(store);
        ctrl.Apply(Snapshot(WithoutChip(null)));

        ctrl.DismissCommand.Execute(null);

        UiSettings saved = store.Load();
        Assert.Equal((ThemeChoice.Terminal, "1.2.3"), (saved.Theme, saved.DismissedUpdateVersion));
        Assert.Equal(SensorDriverController.HintKey(WithoutChip(null)), saved.DismissedSensorDriverHint);
    }

    [Theory]
    [InlineData(SensorDriverController.ExitNoChip, SensorDriverResult.NoChip)]
    [InlineData(SensorDriverController.ExitConflict, SensorDriverResult.Conflict)]
    public async Task ALoadThatGaveUp_IsRememberedAcrossARestart(int exitCode, SensorDriverResult expected)
    {
        UiSettingsStore store = NewStore();
        var loader = new FakeLoader();
        SensorDriverController ctrl = WithStore(store, loader);
        ctrl.Apply(Snapshot(NotLoaded()));
        await LoadAndEnd(ctrl, loader, exitCode);

        SensorDriverController next = WithStore(store);
        next.Apply(Snapshot(NotLoaded()));

        Assert.Equal(expected, next.Result);
        Assert.True(next.IsInfo);
        Assert.True(next.ShowRetryButton);
        Assert.False(next.ShowLoadButton);
        Assert.True(next.CanDismiss);
        Assert.False(next.NeedsSetup);
        Assert.False(next.HasResultOutput); // the output is not kept - "Details" would hold only the exit code
    }

    [Fact]
    public async Task ARememberedGiveUp_SurvivesGoingOffline_AndEndsWithASuccess()
    {
        UiSettingsStore store = NewStore();
        var loader = new FakeLoader();
        SensorDriverController ctrl = WithStore(store, loader);
        ctrl.Apply(Snapshot(NotLoaded()));
        await LoadAndEnd(ctrl, loader, SensorDriverController.ExitNoChip);

        ctrl.Apply(Snapshot(null, connected: false));
        ctrl.Apply(Snapshot(NotLoaded()));
        Assert.Equal(SensorDriverResult.NoChip, ctrl.Result);

        await LoadAndEnd(ctrl, loader, 0);
        Assert.Null(store.Load().GaveUpSensorDriverHint);
    }

    [Fact]
    public async Task AnotherHint_OrNoneWhileConnected_ForgetsTheGiveUp()
    {
        UiSettingsStore store = NewStore();
        var loader = new FakeLoader();
        SensorDriverController ctrl = WithStore(store, loader);
        ctrl.Apply(Snapshot(NotLoaded()));
        await LoadAndEnd(ctrl, loader, SensorDriverController.ExitConflict);

        ctrl.Apply(Snapshot(WithoutChip("it87")));
        Assert.Null(store.Load().GaveUpSensorDriverHint);
        ctrl.Apply(Snapshot(NotLoaded()));
        Assert.Equal(SensorDriverResult.None, ctrl.Result);
        Assert.True(ctrl.NeedsSetup);

        await LoadAndEnd(ctrl, loader, SensorDriverController.ExitNoChip);
        ctrl.Apply(Snapshot(null)); // the daemon reports nothing missing
        Assert.Null(store.Load().GaveUpSensorDriverHint);
    }

    [Fact]
    public void NeedsSetup_OnlyWhileNotLoaded_WithSomethingOnOffer()
    {
        var (ctrl, _) = Create();
        ctrl.Apply(Snapshot(NotLoaded()));
        Assert.True(ctrl.NeedsSetup);

        var (noPkexec, _) = Create(pkexec: false);
        noPkexec.Apply(Snapshot(NotLoaded()));
        Assert.True(noPkexec.NeedsSetup); // the command for a terminal is on offer

        var (noCommand, _) = Create();
        noCommand.Apply(Snapshot(new SensorDriverReading(SensorDriverProblem.NotLoaded, null, null)));
        Assert.False(noCommand.NeedsSetup);

        var (withoutChip, _) = Create();
        withoutChip.Apply(Snapshot(WithoutChip("it87")));
        Assert.False(withoutChip.NeedsSetup);

        ctrl.DismissCommand.Execute(null);
        Assert.False(ctrl.NeedsSetup);
    }

    private static SensorDriverReading PawnIoMissing() => new(SensorDriverProblem.NotInstalled, "PawnIO", null);

    [Fact]
    public async Task NotInstalled_LinksTheDriversSite_AndOffersNoLoad()
    {
        var opened = new List<string>();
        var ctrl = new SensorDriverController(new FakeLoader(), openUrl: url => { opened.Add(url); return Task.FromResult(true); });
        ctrl.Apply(Snapshot(PawnIoMissing()));

        Assert.True(ctrl.ShowCard);
        Assert.True(ctrl.NeedsInstall);
        Assert.True(ctrl.NeedsSetup); // the overview leads to the card
        Assert.True(ctrl.IsWarning);
        Assert.Equal(Localizer.Instance["SensorDriver.NotInstalledText"], ctrl.Text);
        Assert.False(ctrl.ShowLoadButton);
        Assert.False(ctrl.HasManualCommand);

        await ctrl.OpenDriverPageCommand.ExecuteAsync(null);
        Assert.Equal(["https://pawnio.eu"], opened); // the app's own constant, never a page named over IPC
    }

    [Fact]
    public void NotInstalled_HiddenByTheUser_NeedsNoSetup()
    {
        var ctrl = new SensorDriverController(new FakeLoader());
        ctrl.Apply(Snapshot(PawnIoMissing()));

        ctrl.DismissCommand.Execute(null);

        Assert.False(ctrl.ShowCard);
        Assert.False(ctrl.NeedsSetup);
    }

    [Fact]
    public async Task AnotherDriverToInstall_GetsTheGenericText_AndNoLink()
    {
        var opened = new List<string>();
        var ctrl = new SensorDriverController(new FakeLoader(), openUrl: url => { opened.Add(url); return Task.FromResult(true); });
        ctrl.Apply(Snapshot(new SensorDriverReading(SensorDriverProblem.NotInstalled, "Other", null)));

        Assert.False(ctrl.NeedsInstall);
        Assert.False(ctrl.NeedsSetup);
        Assert.Equal(Localizer.Instance["SensorDriver.UnknownText"], ctrl.Text);
        await ctrl.OpenDriverPageCommand.ExecuteAsync(null);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task OpenDriverPage_OpensNothing_ForADriverToLoad()
    {
        var opened = new List<string>();
        var ctrl = new SensorDriverController(new FakeLoader(), openUrl: url => { opened.Add(url); return Task.FromResult(true); });
        ctrl.Apply(Snapshot(NotLoaded()));

        Assert.False(ctrl.NeedsInstall);
        await ctrl.OpenDriverPageCommand.ExecuteAsync(null);
        Assert.Empty(opened);
    }

    [Fact]
    public void Copied_ShowsItsFeedback_ThenReverts()
    {
        // Without a synchronization context the clock's timer runs the reset right inside Advance.
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            CopiedFeedbackRevertsInline();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static void CopiedFeedbackRevertsInline()
    {
        var clock = new ManualClock();
        var ctrl = new SensorDriverController(new FakeLoader(), clock: clock);
        string copy = ctrl.CopyLabel;

        ctrl.MarkCopied();
        Assert.Equal(Localizer.Instance["OfflineBanner.Copied"], ctrl.CopyLabel);

        clock.Advance(SensorDriverController.CopiedFeedback);
        Assert.Equal(copy, ctrl.CopyLabel);
    }
}
