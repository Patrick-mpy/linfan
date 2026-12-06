// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;

namespace LinFan.App.Services;

/// <summary>
/// Takes who and where out of text meant to be shared (the diagnosis ZIP, a copied log): the home folder becomes
/// <c>~</c>, the account name <c>&lt;user&gt;</c>, the computer's name <c>&lt;host&gt;</c>. Names count only as whole
/// words, and one shorter than <see cref="MinNameLength"/> is left alone - "max" in every "max." would ruin the text and
/// hide nothing.
/// </summary>
public sealed class DiagnosisRedactor
{
    public const int MinNameLength = 3;

    private readonly List<(Regex Pattern, string Replacement)> _rules = new();

    public DiagnosisRedactor(string? home, string? user, string? host) : this(home, [user], [host])
    {
    }

    /// <param name="users">Names of the account (the profile folder may be named differently from the login).</param>
    /// <param name="hosts">Names of the computer (Windows: the NetBIOS name and the longer DNS name).</param>
    public DiagnosisRedactor(string? home, IEnumerable<string?> users, IEnumerable<string?> hosts)
    {
        if (!string.IsNullOrWhiteSpace(home) && home.Trim().Length > 1)
        {
            string trimmed = home.Trim().TrimEnd('/', '\\');
            // As it stands, with the other separator, and JSON-escaped (a path inside the config or a quoted message).
            foreach (string variant in new[] { trimmed.Replace("\\", "\\\\"), trimmed, trimmed.Replace('\\', '/') }.Distinct())
                _rules.Add((new Regex(Regex.Escape(variant) + @"(?![\w.-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "~"));
        }
        // The longer name first: a host is often named after its user ("anna-laptop").
        var names = hosts.Select(h => (Name: h, Replacement: "<host>"))
            .Concat(users.Select(u => (Name: u, Replacement: "<user>")))
            .Where(n => n.Name is { } v && v.Trim().Length >= MinNameLength)
            .Select(n => (Name: n.Name!.Trim(), n.Replacement))
            .DistinctBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(n => n.Name.Length);
        foreach ((string name, string replacement) in names)
        {
            _rules.Add((new Regex(@"(?<![\p{L}\p{N}_])" + Regex.Escape(name) + @"(?![\p{L}\p{N}_])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), replacement));
        }
    }

    /// <summary>The one for this session: its home folder, account and computer.</summary>
    public static DiagnosisRedactor ForCurrentUser()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? dnsName = null;
        try { dnsName = System.Net.Dns.GetHostName(); }
        catch { /* the machine name still counts */ }
        return new DiagnosisRedactor(home,
            [Environment.UserName, Path.GetFileName(home.TrimEnd('/', '\\'))],
            [Environment.MachineName, dnsName, dnsName?.Split('.')[0]]);
    }

    public string Redact(string text)
    {
        foreach ((Regex pattern, string replacement) in _rules)
            text = pattern.Replace(text, replacement);
        return text;
    }
}
