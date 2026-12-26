// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using LinFan.App.Services;
using Xunit;

namespace LinFan.App.Tests;

public class UpdateCheckServiceTests
{
    private static readonly SemVer Current = new(0, 1, 0, null);

    private static UpdateCheckService With(HttpStatusCode status, string body) =>
        new(new HttpClient(new StubHandler((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body) })), "o/r");

    [Fact]
    public async Task NewerRelease_ReturnsUpdateInfo()
    {
        var svc = With(HttpStatusCode.OK,
            """{ "tag_name": "v0.2.0", "html_url": "https://github.com/o/r/releases/tag/v0.2.0" }""");

        UpdateInfo? info = (await svc.CheckAsync(Current)).Newer;

        Assert.NotNull(info);
        Assert.Equal("0.2.0", info!.LatestVersion);
        Assert.Equal("https://github.com/o/r/releases/tag/v0.2.0", info.ReleaseUrl);
    }

    [Fact]
    public async Task SameVersion_IsUpToDate()
    {
        var svc = With(HttpStatusCode.OK, """{ "tag_name": "0.1.0" }""");
        Assert.Equal(UpdateCheckResult.UpToDate, await svc.CheckAsync(Current));
    }

    [Fact]
    public async Task OlderVersion_IsUpToDate()
    {
        var svc = With(HttpStatusCode.OK, """{ "tag_name": "0.0.9" }""");
        Assert.Equal(UpdateCheckResult.UpToDate, await svc.CheckAsync(Current));
    }

    [Fact]
    public async Task NotFound_Fails() // a repo that is gone or renamed must not read as "up to date"
    {
        var svc = With(HttpStatusCode.NotFound, "Not Found");
        Assert.Equal(UpdateCheckResult.Failed, await svc.CheckAsync(Current));
    }

    [Fact]
    public async Task RateLimited_Fails()
    {
        var svc = With(HttpStatusCode.Forbidden, "rate limit");
        Assert.Equal(UpdateCheckResult.Failed, await svc.CheckAsync(Current));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{ }")]                       // kein tag_name
    [InlineData("""{ "tag_name": 42 }""")]    // tag_name kein String
    [InlineData("""{ "tag_name": "garbage" }""")]
    public async Task MalformedOrMissing_Fails(string body)
    {
        var svc = With(HttpStatusCode.OK, body);
        Assert.Equal(UpdateCheckResult.Failed, await svc.CheckAsync(Current));
    }

    [Fact]
    public async Task MissingHtmlUrl_FallsBackToReleasesLatest()
    {
        var svc = With(HttpStatusCode.OK, """{ "tag_name": "0.2.0" }""");
        UpdateInfo? info = (await svc.CheckAsync(Current)).Newer;
        Assert.Equal("https://github.com/o/r/releases/latest", info!.ReleaseUrl);
    }

    [Theory]
    [InlineData("""\\attacker\share\setup.exe""")]
    [InlineData("C:\\Windows\\System32\\calc.exe")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("http://github.com/o/r/releases/tag/v0.2.0")]
    [InlineData("https://github.com.evil.example/o/r/releases/tag/v0.2.0")]
    [InlineData("https://evil.example/o/r/releases/tag/v0.2.0")]
    [InlineData("https://user@github.com/o/r/releases/tag/v0.2.0")]
    [InlineData("https://github.com:8443/o/r/releases/tag/v0.2.0")]
    [InlineData("https://github.com/other/repo/releases/tag/v0.2.0")]
    [InlineData("https://github.com/o/r/archive/v0.2.0.zip")]
    [InlineData("releases/tag/v0.2.0")]
    public async Task AReleaseUrlOutsideThisReposReleasePages_FallsBackToReleasesLatest(string htmlUrl)
    {
        var svc = With(HttpStatusCode.OK,
            $$"""{ "tag_name": "0.2.0", "html_url": {{System.Text.Json.JsonSerializer.Serialize(htmlUrl)}} }""");

        UpdateInfo? info = (await svc.CheckAsync(Current)).Newer;

        Assert.Equal("https://github.com/o/r/releases/latest", info!.ReleaseUrl);
    }

    private const string Digest = "sha256:00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const string SetupUrl = "https://github.com/o/r/releases/download/v0.2.0/LinFan-Setup-0.2.0-win-x64.exe";

    private static string ReleaseWith(string asset) => $$"""{ "tag_name": "v0.2.0", "assets": [ {{asset}} ] }""";

    private static string Asset(
        string name = "LinFan-Setup-0.2.0-win-x64.exe", string url = SetupUrl, string size = "1234",
        string digest = $"\"{Digest}\"") =>
        $$"""{ "name": "{{name}}", "browser_download_url": "{{url}}", "size": {{size}}, "digest": {{digest}} }""";

    [Fact]
    public async Task TheReleasesSetup_IsReadWithSizeAndDigest()
    {
        var svc = With(HttpStatusCode.OK, ReleaseWith(
            """{ "name": "linfan-0.2.0-win-x64.zip", "browser_download_url": "https://github.com/o/r/releases/download/v0.2.0/linfan-0.2.0-win-x64.zip", "size": 9, "digest": "sha256:00" }, """
            + Asset()));

        UpdateSetupAsset? setup = (await svc.CheckAsync(Current)).Newer!.Setup;

        Assert.NotNull(setup);
        Assert.Equal("LinFan-Setup-0.2.0-win-x64.exe", setup!.Name);
        Assert.Equal("0.2.0", setup.Version);
        Assert.Equal(SetupUrl, setup.DownloadUrl.AbsoluteUri);
        Assert.Equal(1234, setup.Size);
        Assert.Equal(Convert.FromHexString(Digest["sha256:".Length..]), setup.Sha256);
    }

    [Theory]
    [InlineData("LinFan-Setup-0.1.9-win-x64.exe", SetupUrl, "1234", $"\"{Digest}\"")]                      // another version's name
    [InlineData("LinFan-Setup-0.2.0-win-x64.exe", "https://evil.example/LinFan-Setup-0.2.0-win-x64.exe", "1234", $"\"{Digest}\"")]
    [InlineData("LinFan-Setup-0.2.0-win-x64.exe", "https://github.com/other/repo/releases/download/v0.2.0/LinFan-Setup-0.2.0-win-x64.exe", "1234", $"\"{Digest}\"")]
    [InlineData("LinFan-Setup-0.2.0-win-x64.exe", "http://github.com/o/r/releases/download/v0.2.0/LinFan-Setup-0.2.0-win-x64.exe", "1234", $"\"{Digest}\"")]
    [InlineData("LinFan-Setup-0.2.0-win-x64.exe", "https://github.com/o/r/releases/download/v0.2.0/other.exe", "1234", $"\"{Digest}\"")]
    [InlineData("LinFan-Setup-0.2.0-win-x64.exe", SetupUrl, "0", $"\"{Digest}\"")]
    [InlineData("LinFan-Setup-0.2.0-win-x64.exe", SetupUrl, "1234", "null")]                                // no digest (older releases)
    [InlineData("LinFan-Setup-0.2.0-win-x64.exe", SetupUrl, "1234", "\"sha1:0011223344556677889900112233445566778899\"")]
    [InlineData("LinFan-Setup-0.2.0-win-x64.exe", SetupUrl, "1234", "\"sha256:zz112233445566778899aabbccddeeff00112233445566778899aabbccddeeff\"")]
    [InlineData("LinFan-Setup-0.2.0-win-x64.exe", SetupUrl, "1234", "\"sha256:0011\"")]
    public async Task AnUnusableSetupAsset_OffersNoSetup_ButStillTheRelease(string name, string url, string size, string digest)
    {
        var svc = With(HttpStatusCode.OK, ReleaseWith(Asset(name, url, size, digest)));

        UpdateInfo? info = (await svc.CheckAsync(Current)).Newer;

        Assert.NotNull(info);
        Assert.Null(info!.Setup);
    }

    [Fact]
    public async Task AReleaseWithoutAssets_OffersNoSetup()
    {
        var svc = With(HttpStatusCode.OK, """{ "tag_name": "v0.2.0" }""");
        Assert.Null((await svc.CheckAsync(Current)).Newer!.Setup);
    }

    [Fact]
    public async Task NetworkError_Fails()
    {
        var svc = new UpdateCheckService(
            new HttpClient(new StubHandler((_, _) => throw new HttpRequestException("offline"))), "o/r");
        Assert.Equal(UpdateCheckResult.Failed, await svc.CheckAsync(Current));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> _respond;
        public StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) => _respond = respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(_respond(request, ct));
    }
}
