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
                new UpdateInfo(latest.ToString(), ReleasePage(html) ?? $"https://github.com/{_slug}/releases/latest",
                    SetupAsset(root, latest)));
        }
        catch
        {
            return UpdateCheckResult.Failed; // Netz-/Parse-/Abbruchfehler
        }
    }

    /// <summary>A setup larger than this is no LinFan setup (about 40 MB today) - it would only fill the temp folder.</summary>
    private const long MaxSetupSize = 512L * 1024 * 1024;

    /// <summary>
    /// The release's Windows setup, or <c>null</c> when it lists none, or one whose URL, size or digest is unusable - the
    /// GUI then offers the release page only. Only the exact name the release pipeline gives this version's setup
    /// (<c>OutputBaseFilename</c> in <c>linfan.iss</c>) counts, so a renamed or extra asset never gets run.
    /// </summary>
    private UpdateSetupAsset? SetupAsset(JsonElement release, SemVer version)
    {
        if (!release.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
            return null;
        string name = $"LinFan-Setup-{version}-win-x64.exe";
        // SemVer keeps any prerelease text; a name that is not a plain file name never becomes a path.
        if (!string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal) || name.Contains('\\'))
            return null;
        foreach (JsonElement asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object
                || !asset.TryGetProperty("name", out JsonElement n) || n.ValueKind != JsonValueKind.String
                || !string.Equals(n.GetString(), name, StringComparison.Ordinal))
                continue;
            if (!asset.TryGetProperty("browser_download_url", out JsonElement u) || u.ValueKind != JsonValueKind.String
                || ReleaseDownload(u.GetString(), name) is not { } url
                || !asset.TryGetProperty("size", out JsonElement s) || !s.TryGetInt64(out long size)
                || size is <= 0 or > MaxSetupSize
                || !asset.TryGetProperty("digest", out JsonElement d) || d.ValueKind != JsonValueKind.String
                || Sha256Digest(d.GetString()) is not { } sha256)
                return null;
            return new UpdateSetupAsset(name, version.ToString(), url, size, sha256);
        }
        return null;
    }

    /// <summary>
    /// <paramref name="url"/> if it downloads <paramref name="name"/> from a release of this repo on github.com, else
    /// <c>null</c> - like <see cref="ReleasePage"/>, whoever answers in place of the API cannot point the download
    /// elsewhere. GitHub redirects it to its asset host; the hash and the signature check what arrives.
    /// </summary>
    private Uri? ReleaseDownload(string? url, string name) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
        && uri.IsDefaultPort
        && uri.UserInfo.Length == 0
        && uri.Query.Length == 0
        && uri.AbsolutePath.StartsWith($"/{_slug}/releases/download/", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.EndsWith("/" + name, StringComparison.Ordinal)
            ? uri
            : null;

    /// <summary>The 32 bytes of a <c>sha256:&lt;64 hex&gt;</c> digest, else <c>null</c> (missing, another algorithm, malformed).</summary>
    private static byte[]? Sha256Digest(string? digest)
    {
        const string prefix = "sha256:";
        if (digest is null || !digest.StartsWith(prefix, StringComparison.Ordinal) || digest.Length != prefix.Length + 64)
            return null;
        try
        {
            return Convert.FromHexString(digest.AsSpan(prefix.Length));
        }
        catch (FormatException)
        {
            return null;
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
