// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;

namespace LinFan.App.Services;

/// <summary>
/// Prüft die GitHub-<i>latest-release</i>-API (<c>api.github.com/repos/{slug}/releases/latest</c>) und meldet eine
/// neuere Version. Nativ über <see cref="HttpClient"/> (keine zusätzliche Abhängigkeit). Never throws: every error -
/// offline, timeout, an HTTP error (404 for a missing or renamed repo, 403 rate limit), broken JSON - is
/// <see cref="UpdateCheckOutcome.Failed"/>, so the update notice stays purely additive.
/// </summary>
public sealed class UpdateCheckService : IUpdateCheckService
{
    /// <summary>
    /// Ziel-Repo (<c>owner/name</c>): der öffentliche GitHub-Mirror.
    /// </summary>
    public const string DefaultRepoSlug = "Patrick-mpy/linfan";

    private readonly HttpClient _http;
    private readonly string _slug;

    /// <param name="http">Injizierbar für Tests; Standard ist ein eigener Client mit kurzem Timeout.</param>
    /// <param name="repoSlug">Ziel-Repo; Standard <see cref="DefaultRepoSlug"/>.</param>
    public UpdateCheckService(HttpClient? http = null, string? repoSlug = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        _slug = repoSlug ?? DefaultRepoSlug;

        // GitHub verlangt einen User-Agent; ohne ihn kommt 403 zurück. Accept-Header ist gute Praxis.
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("LinFan-UpdateCheck");
        if (!_http.DefaultRequestHeaders.Accept.Any())
            _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public async Task<UpdateCheckResult> CheckAsync(SemVer current, CancellationToken ct = default)
    {
        try
        {
            string url = $"https://api.github.com/repos/{_slug}/releases/latest";
            using HttpResponseMessage resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return UpdateCheckResult.Failed; // 404 (repo gone or renamed), 403 (rate limit), 5xx …

            await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("tag_name", out JsonElement tag)
                || tag.ValueKind != JsonValueKind.String
                || !SemVer.TryParse(tag.GetString(), out SemVer latest))
                return UpdateCheckResult.Failed;

            if (latest.CompareTo(current) <= 0)
                return UpdateCheckResult.UpToDate;

            string? html = root.TryGetProperty("html_url", out JsonElement h) && h.ValueKind == JsonValueKind.String
                ? h.GetString()
                : null;
            return UpdateCheckResult.Available(
                new UpdateInfo(latest.ToString(), ReleasePage(html) ?? $"https://github.com/{_slug}/releases/latest"));
        }
        catch
        {
            return UpdateCheckResult.Failed; // Netz-/Parse-/Abbruchfehler
        }
    }

    /// <summary>
    /// <paramref name="url"/> if it is a release page of this repo on github.com, else <c>null</c>. The link goes to the
    /// shell (<c>UseShellExecute</c>), which on Windows also runs a UNC or local program path - so only a page the
    /// fallback could have named is accepted, whoever answers in place of the API.
    /// </summary>
    private string? ReleasePage(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
        && uri.IsDefaultPort
        && uri.UserInfo.Length == 0
        && uri.AbsolutePath.StartsWith($"/{_slug}/releases/", StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri
            : null;
}
