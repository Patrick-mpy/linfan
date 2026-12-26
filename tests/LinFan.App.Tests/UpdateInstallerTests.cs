// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using System.Security.Cryptography;
using LinFan.App.Services;
using Xunit;

namespace LinFan.App.Tests;

public class UpdateInstallerTests : IDisposable
{
    private static readonly byte[] Payload = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "linfan-updinst-" + Guid.NewGuid().ToString("N"));
    private readonly List<UpdateInstallProgress> _progress = new();

    private static UpdateSetupAsset Asset(byte[]? sha256 = null, long? size = null) =>
        new("LinFan-Setup-0.7.0-win-x64.exe", "0.7.0",
            new Uri("https://github.com/o/r/releases/download/v0.7.0/LinFan-Setup-0.7.0-win-x64.exe"),
            size ?? Payload.Length, sha256 ?? SHA256.HashData(Payload));

    private UpdateInstaller New(
        Func<HttpResponseMessage>? respond = null, PublisherSignature self = PublisherSignature.None,
        PublisherSignature setup = PublisherSignature.None, Func<string, Task<bool>>? runSetup = null,
        Func<string, string, bool>? isRelease = null) =>
        new(new HttpClient(new StubHandler(respond ?? (() => Ok(Payload)))),
            path => path == "self.exe" ? self : setup,
            isRelease ?? ((_, version) => version == "0.7.0"),
            runSetup ?? (_ => Task.FromResult(true)), _root, "self.exe");

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    /// <summary>A body without Content-Length, so only the checks while and after reading can catch a wrong size.</summary>
    private static HttpResponseMessage Unannounced(byte[] body) => new(HttpStatusCode.OK) { Content = new UnsizedContent(body) };

    private Task<UpdateInstallOutcome> Install(UpdateInstaller installer, UpdateSetupAsset? asset = null,
        CancellationToken ct = default) =>
        installer.InstallAsync(asset ?? Asset(), _progress.Add, ct);

    [Fact]
    public async Task AMatchingDownload_RunsTheSetup_FromTheDownloadedFile_AndCleansUp()
    {
        string? ran = null;
        byte[]? content = null;
        var installer = New(runSetup: path =>
        {
            ran = path;
            content = File.ReadAllBytes(path);
            return Task.FromResult(true);
        });

        Assert.Equal(UpdateInstallOutcome.SetupEnded, await Install(installer));

        Assert.Equal("LinFan-Setup-0.7.0-win-x64.exe", Path.GetFileName(ran));
        Assert.Equal(Payload, content);
        Assert.False(File.Exists(ran));
        Assert.Equal(UpdateInstallStep.Downloading, _progress[0].Step);
        Assert.Contains(_progress, p => p is { Step: UpdateInstallStep.Downloading, Percent: 100 });
        Assert.Equal(UpdateInstallStep.SetupRunning, _progress[^1].Step);
    }

    [Fact]
    public async Task WhileTheSetupRuns_TheFileCannotBeRewritten()
    {
        if (!OperatingSystem.IsWindows())
            return; // share modes are a Windows lock; elsewhere there is no setup to run
        bool locked = false;
        var installer = New(runSetup: path =>
        {
            try
            {
                using var _ = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            }
            catch (IOException)
            {
                locked = true;
            }
            return Task.FromResult(true);
        });

        await Install(installer);

        Assert.True(locked);
    }

    [Fact]
    public async Task AHashMismatch_RunsNothing()
    {
        bool ran = false;
        var installer = New(runSetup: _ => Task.FromResult(ran = true));

        Assert.Equal(UpdateInstallOutcome.Corrupt, await Install(installer, Asset(sha256: new byte[32])));
        Assert.False(ran);
    }

    [Fact]
    public async Task AnAnnouncedLengthOtherThanTheRelease_IsCorrupt()
    {
        var installer = New(() => Ok(Payload));
        Assert.Equal(UpdateInstallOutcome.Corrupt, await Install(installer, Asset(size: 1000)));
    }

    [Fact]
    public async Task AShorterUnannouncedDownload_IsCorrupt()
    {
        var installer = New(() => Unannounced(Payload[..1000]));
        Assert.Equal(UpdateInstallOutcome.Corrupt, await Install(installer, Asset(size: 1001)));
    }

    [Fact]
    public async Task ALongerUnannouncedDownload_IsCorrupt_AndRunsNothing()
    {
        bool ran = false;
        var installer = New(() => Unannounced(Payload), runSetup: _ => Task.FromResult(ran = true));

        Assert.Equal(UpdateInstallOutcome.Corrupt, await Install(installer, Asset(size: 1000)));
        Assert.False(ran);
        Assert.DoesNotContain(_progress, p => p.Step == UpdateInstallStep.Verifying); // stopped while reading
    }

    [Fact]
    public async Task ASetupWhoseVersionResourceIsNotThisRelease_RunsNothing()
    {
        bool ran = false;
        var installer = New(setup: PublisherSignature.SignPath, isRelease: (_, _) => false,
            runSetup: _ => Task.FromResult(ran = true));

        Assert.Equal(UpdateInstallOutcome.Untrusted, await Install(installer));
        Assert.False(ran);
    }

    [Fact]
    public void AFileWithoutLinFansVersionResource_IsNotItsSetup()
    {
        string file = Path.Combine(Path.GetTempPath(), "linfan-verres-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(file, Payload);
        try
        {
            Assert.False(UpdateInstaller.IsLinFanSetup(file, "0.7.0"));
            Assert.False(UpdateInstaller.IsLinFanSetup(typeof(UpdateTrust).Assembly.Location, "0.7.0"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(PublisherSignature.None, PublisherSignature.Untrusted)]
    [InlineData(PublisherSignature.SignPath, PublisherSignature.None)]
    [InlineData(PublisherSignature.SignPath, PublisherSignature.Untrusted)]
    public async Task ARefusedSignature_RunsNothing(PublisherSignature self, PublisherSignature setup)
    {
        bool ran = false;
        var installer = New(self: self, setup: setup, runSetup: _ => Task.FromResult(ran = true));

        Assert.Equal(UpdateInstallOutcome.Untrusted, await Install(installer));
        Assert.False(ran);
    }

    [Theory]
    [InlineData(PublisherSignature.None, PublisherSignature.None)]
    [InlineData(PublisherSignature.None, PublisherSignature.SignPath)]
    [InlineData(PublisherSignature.SignPath, PublisherSignature.SignPath)]
    public async Task AnAcceptedSignature_RunsTheSetup(PublisherSignature self, PublisherSignature setup)
    {
        var installer = New(self: self, setup: setup);
        Assert.Equal(UpdateInstallOutcome.SetupEnded, await Install(installer));
    }

    [Fact]
    public async Task AnHttpError_IsADownloadFailure()
    {
        var installer = New(() => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Equal(UpdateInstallOutcome.DownloadFailed, await Install(installer));
    }

    [Fact]
    public async Task ANetworkError_IsADownloadFailure()
    {
        var installer = New(() => throw new HttpRequestException("offline"));
        Assert.Equal(UpdateInstallOutcome.DownloadFailed, await Install(installer));
    }

    [Fact]
    public async Task Cancelling_EndsAsCancelled_AndRunsNothing()
    {
        bool ran = false;
        var installer = New(runSetup: _ => Task.FromResult(ran = true));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Equal(UpdateInstallOutcome.Cancelled, await Install(installer, ct: cts.Token));
        Assert.False(ran);
    }

    [Fact]
    public async Task ASetupWindowsDidNotStart_IsReported()
    {
        var installer = New(runSetup: _ => Task.FromResult(false));
        Assert.Equal(UpdateInstallOutcome.NotStarted, await Install(installer));
    }

    [Fact]
    public async Task ALeftoverDownloadOfAnEarlierUpdate_IsRemoved()
    {
        string leftover = Path.Combine(_root, "old");
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "LinFan-Setup-0.6.0-win-x64.exe"), "x");

        await Install(New());

        Assert.False(Directory.Exists(leftover));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private sealed class UnsizedContent(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(respond());
        }
    }
}
