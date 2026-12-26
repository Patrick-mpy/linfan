// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Services;
using Xunit;

namespace LinFan.App.Tests;

public class UpdateControllerTests : IDisposable
{
    private static readonly SemVer Current = new(0, 1, 0, null);
    private readonly List<string> _tempPaths = new();

    private UiSettingsStore NewStore(UiSettings seed)
    {
        string path = Path.Combine(Path.GetTempPath(), "linfan-updtest-" + Guid.NewGuid().ToString("N") + ".json");
        _tempPaths.Add(path);
        var store = new UiSettingsStore(path);
        store.Save(seed);
        return store;
    }

    private static UpdateController New(
        UpdateInfo? result, UiSettingsStore store, FakeService? fake = null, Func<string, Task<bool>>? open = null,
        FakeInstaller? installer = null)
        => new(fake ?? new FakeService(result), store, Current, open ?? (_ => Task.FromResult(true)), marshal: a => a(),
            clock: new ManualClock(), installer: installer ?? new FakeInstaller(supported: false));

    private static readonly UpdateSetupAsset Setup = new(
        "LinFan-Setup-0.2.0-win-x64.exe", "0.2.0", new Uri("https://github.com/o/r/releases/download/v0.2.0/x.exe"), 10, new byte[32]);

    private static readonly UpdateInfo WithSetup = new("0.2.0", "https://example/rel", Setup);

    [Fact]
    public async Task ASetupInstalledCopy_IsOfferedInstall_InsteadOfTheReleasePage()
    {
        var co = New(WithSetup, NewStore(new UiSettings { UpdateChecksEnabled = true }), installer: new FakeInstaller(true));
        Assert.False(co.OffersInstall);
        Assert.False(co.OffersDownload);

        await co.CheckAsync();

        Assert.True(co.OffersInstall);
        Assert.False(co.OffersDownload);
        Assert.True(co.InstallCommand.CanExecute(null));
    }

    [Fact]
    public async Task WithoutSupportOrWithoutASetupAsset_OnlyTheReleasePageIsOffered()
    {
        var unsupported = New(WithSetup, NewStore(new UiSettings { UpdateChecksEnabled = true }), installer: new FakeInstaller(false));
        var noAsset = New(new UpdateInfo("0.2.0", "https://example/rel"), NewStore(new UiSettings { UpdateChecksEnabled = true }),
            installer: new FakeInstaller(true));
        await unsupported.CheckAsync();
        await noAsset.CheckAsync();

        Assert.False(unsupported.OffersInstall);
        Assert.True(unsupported.OffersDownload);
        Assert.False(noAsset.OffersInstall);
        Assert.True(noAsset.OffersDownload);
        Assert.False(noAsset.InstallCommand.CanExecute(null));
    }

    [Fact]
    public async Task Installing_ShowsTheSteps_AndCanBeCancelledOnlyWhileDownloading()
    {
        var installer = new FakeInstaller(true);
        var co = New(WithSetup, NewStore(new UiSettings { UpdateChecksEnabled = true }), installer: installer);
        await co.CheckAsync();

        Task run = co.InstallCommand.ExecuteAsync(null);
        Assert.True(co.IsInstalling);
        Assert.False(co.InstallCommand.CanExecute(null));
        installer.Report(new UpdateInstallProgress(UpdateInstallStep.Downloading, 40));
        Assert.True(co.IsDownloading);
        Assert.Equal(40, co.InstallPercent);
        Assert.Equal("Update wird geladen … 40 %", co.InstallText);
        Assert.True(co.CancelInstallCommand.CanExecute(null));

        installer.Report(new UpdateInstallProgress(UpdateInstallStep.SetupRunning, 100));
        Assert.False(co.IsDownloading);
        Assert.False(co.CancelInstallCommand.CanExecute(null));
        Assert.StartsWith("Windows fragt gleich", co.InstallText);

        installer.Finish(UpdateInstallOutcome.SetupEnded);
        await run;
        Assert.False(co.IsInstalling);
        Assert.StartsWith("Das Update wurde nicht installiert", co.InstallText);
        Assert.True(co.InstallCommand.CanExecute(null)); // try again
    }

    [Fact]
    public async Task Cancel_CancelsTheDownload_AndSaysSo_WithoutAWarning()
    {
        var installer = new FakeInstaller(true);
        var co = New(WithSetup, NewStore(new UiSettings { UpdateChecksEnabled = true }), installer: installer);
        await co.CheckAsync();
        Task run = co.InstallCommand.ExecuteAsync(null);

        co.CancelInstallCommand.Execute(null);

        Assert.True(installer.Token.IsCancellationRequested);
        installer.Finish(UpdateInstallOutcome.Cancelled);
        await run;
        Assert.Equal("Update abgebrochen.", co.InstallText);
        Assert.False(co.InstallFailed);
        Assert.True(co.OffersInstall);
    }

    [Fact]
    public async Task Later_InTheBanner_CancelsARunningDownload()
    {
        var installer = new FakeInstaller(true);
        var co = New(WithSetup, NewStore(new UiSettings { UpdateChecksEnabled = true }), installer: installer);
        await co.CheckAsync();
        Task run = co.InstallCommand.ExecuteAsync(null);

        co.DismissCommand.Execute(null);

        Assert.True(installer.Token.IsCancellationRequested);
        installer.Finish(UpdateInstallOutcome.Cancelled);
        await run;
    }

    [Fact]
    public async Task UnsavedChangesOrARunningDeviceAction_BlockInstall_WithTheReasonAsTooltip()
    {
        var co = New(WithSetup, NewStore(new UiSettings { UpdateChecksEnabled = true }), installer: new FakeInstaller(true));
        await co.CheckAsync();

        co.SetInstallBlock(unsavedChanges: true, deviceBusy: false);
        Assert.False(co.InstallCommand.CanExecute(null));
        Assert.StartsWith("Übernimm oder verwirf zuerst", co.InstallTooltip);

        co.SetInstallBlock(unsavedChanges: false, deviceBusy: true);
        Assert.False(co.InstallCommand.CanExecute(null));
        Assert.StartsWith("Warte, bis die Kalibrierung", co.InstallTooltip);

        co.SetInstallBlock(unsavedChanges: false, deviceBusy: false);
        Assert.True(co.InstallCommand.CanExecute(null));
        Assert.StartsWith("Lädt die neue Version", co.InstallTooltip);
    }

    [Fact]
    public async Task ARefusedSignature_SwitchesToTheReleasePage_UntilANewerReleaseComes()
    {
        var installer = new FakeInstaller(true);
        var fake = new FakeService(WithSetup);
        var co = New(null, NewStore(new UiSettings { UpdateChecksEnabled = true }), fake, installer: installer);
        await co.CheckAsync();
        Task run = co.InstallCommand.ExecuteAsync(null);
        installer.Finish(UpdateInstallOutcome.Untrusted);
        await run;

        Assert.False(co.OffersInstall);
        Assert.True(co.OffersDownload);
        Assert.StartsWith("LinFan konnte nicht bestätigen", co.InstallText);
        Assert.True(co.InstallFailed);

        await co.CheckNowCommand.ExecuteAsync(null); // same release: still refused
        Assert.False(co.OffersInstall);

        fake.Result = UpdateCheckResult.Available(WithSetup with { LatestVersion = "0.2.1" });
        await co.CheckNowCommand.ExecuteAsync(null);
        Assert.True(co.OffersInstall);
        Assert.Equal("", co.InstallText);
    }

    [Fact]
    public async Task NewerVersion_NotDismissed_ShowsBanner()
    {
        var co = New(new UpdateInfo("0.2.0", "https://example/rel"), NewStore(new UiSettings { UpdateChecksEnabled = true }));
        await co.CheckAsync();
        Assert.True(co.UpdateAvailable);
        Assert.Equal("0.2.0", co.LatestVersion);
    }

    [Fact]
    public async Task OptOut_SkipsCheckEntirely()
    {
        var fake = new FakeService(new UpdateInfo("0.2.0", "https://example/rel"));
        var co = New(null, NewStore(new UiSettings { UpdateChecksEnabled = false }), fake);
        await co.CheckAsync();
        Assert.False(co.UpdateAvailable);
        Assert.Equal(0, fake.Calls); // Opt-out fragt gar nicht erst ab
    }

    [Fact]
    public async Task DismissedSameVersion_SuppressesBanner()
    {
        var store = NewStore(new UiSettings { UpdateChecksEnabled = true, DismissedUpdateVersion = "0.2.0" });
        var co = New(new UpdateInfo("0.2.0", "https://example/rel"), store);
        await co.CheckAsync();
        Assert.False(co.UpdateAvailable);
    }

    [Fact]
    public async Task DismissedOlderVersion_StillShows()
    {
        var store = NewStore(new UiSettings { UpdateChecksEnabled = true, DismissedUpdateVersion = "0.1.5" });
        var co = New(new UpdateInfo("0.2.0", "https://example/rel"), store);
        await co.CheckAsync();
        Assert.True(co.UpdateAvailable); // neuere Version als die weggeklickte → wieder anzeigen
    }

    [Fact]
    public async Task ServiceReturnsNull_NoBanner()
    {
        var co = New(null, NewStore(new UiSettings { UpdateChecksEnabled = true }));
        await co.CheckAsync();
        Assert.False(co.UpdateAvailable);
    }

    [Fact]
    public async Task Dismiss_PersistsVersion_AndHidesBanner()
    {
        var store = NewStore(new UiSettings { UpdateChecksEnabled = true });
        var co = New(new UpdateInfo("0.2.0", "https://example/rel"), store);
        await co.CheckAsync();
        Assert.True(co.UpdateAvailable);

        co.DismissCommand.Execute(null);

        Assert.False(co.UpdateAvailable);
        Assert.Equal("0.2.0", store.Load().DismissedUpdateVersion);
    }

    [Fact]
    public async Task OpenRelease_OpensReleaseUrl()
    {
        string? opened = null;
        var co = New(new UpdateInfo("0.2.0", "https://example/rel"),
            NewStore(new UiSettings { UpdateChecksEnabled = true }),
            open: u => { opened = u; return Task.FromResult(true); });
        await co.CheckAsync();

        await co.OpenReleaseCommand.ExecuteAsync(null);

        Assert.Equal("https://example/rel", opened);
    }

    [Fact]
    public async Task CheckNow_RunsDespiteTheOptOut_AndShowsNoBanner()
    {
        var fake = new FakeService(new UpdateInfo("0.2.0", "https://example/rel"));
        var co = New(null, NewStore(new UiSettings { UpdateChecksEnabled = false }), fake);
        Assert.Equal("Noch nicht nach Updates gesucht.", co.StatusText);

        await co.CheckNowCommand.ExecuteAsync(null);

        Assert.Equal(1, fake.Calls);
        Assert.False(co.UpdateAvailable);
        Assert.True(co.NewerKnown);
        Assert.Equal("Version 0.2.0 ist da. Deine Einstellungen bleiben beim Update erhalten.", co.StatusText);
    }

    [Fact]
    public async Task ADismissedVersion_StillShowsInTheSettings()
    {
        var store = NewStore(new UiSettings { UpdateChecksEnabled = true, DismissedUpdateVersion = "0.2.0" });
        var co = New(new UpdateInfo("0.2.0", "https://example/rel"), store);
        await co.CheckAsync();
        Assert.False(co.UpdateAvailable);
        Assert.True(co.NewerKnown);
    }

    [Fact]
    public async Task StatusText_NamesTheOutcomeAndTime()
    {
        var fake = new FakeService(null);
        var co = New(null, NewStore(new UiSettings { UpdateChecksEnabled = true }), fake);
        await co.CheckAsync();
        var clock = new ManualClock();
        string at = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), clock.LocalTimeZone).ToString("HH:mm");
        Assert.Equal($"Du bist auf dem neuesten Stand. Zuletzt geprüft um {at}.", co.StatusText);

        fake.Result = UpdateCheckResult.Failed;
        await co.CheckNowCommand.ExecuteAsync(null);
        Assert.Equal($"GitHub war um {at} nicht erreichbar. Versuch es später noch einmal.", co.StatusText);
        Assert.Equal("Jetzt prüfen", co.CheckLabel);
    }

    public void Dispose()
    {
        foreach (string p in _tempPaths)
            try { File.Delete(p); } catch { /* best effort */ }
    }

    private sealed class FakeInstaller(bool supported) : IUpdateInstaller
    {
        private TaskCompletionSource<UpdateInstallOutcome> _done = new();
        private Action<UpdateInstallProgress>? _progress;
        public CancellationToken Token { get; private set; }
        public bool IsSupported => supported;

        public Task<UpdateInstallOutcome> InstallAsync(
            UpdateSetupAsset setup, Action<UpdateInstallProgress> progress, CancellationToken ct)
        {
            _done = new TaskCompletionSource<UpdateInstallOutcome>();
            _progress = progress;
            Token = ct;
            return _done.Task;
        }

        public void Report(UpdateInstallProgress p) => _progress!(p);
        public void Finish(UpdateInstallOutcome outcome) => _done.SetResult(outcome);
    }

    private sealed class FakeService : IUpdateCheckService
    {
        public UpdateCheckResult Result { get; set; }
        public int Calls { get; private set; }
        public FakeService(UpdateInfo? result) =>
            Result = result is null ? UpdateCheckResult.UpToDate : UpdateCheckResult.Available(result);
        public Task<UpdateCheckResult> CheckAsync(SemVer current, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(Result);
        }
    }
}
