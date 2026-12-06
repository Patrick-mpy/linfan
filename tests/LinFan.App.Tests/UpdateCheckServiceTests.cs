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
