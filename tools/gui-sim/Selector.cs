// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;

namespace LinFan.GuiSim;

/// <summary>
/// Finds visible controls: <c>#Name</c>, <c>@AutomationId</c>, <c>text:Visible text</c> (a text block or text box
/// with exactly that text, else containing it, case-insensitive), <c>Type</c> (the control's class name), each with an
/// optional <c>[n]</c> (0-based, in <see cref="Ui.Visible"/> order). <c>a &gt;&gt; b</c> looks for b inside the first
/// (or the <c>[n]</c>th) match of a.
/// </summary>
internal sealed partial class Selector
{
    private readonly List<(char Kind, string Value, int? Index)> _parts = new();

    private Selector(string text) => Text = text;

    public string Text { get; }

    public static Selector Parse(string text)
    {
        var selector = new Selector(text.Trim());
        foreach (string raw in text.Split(">>"))
        {
            string part = raw.Trim();
            int? index = null;
            if (IndexSuffix().Match(part) is { Success: true } m)
            {
                index = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                part = part[..m.Index].TrimEnd();
            }
            (char kind, string value) = part switch
            {
                ['#', .. var name] => ('#', name),
                ['@', .. var id] => ('@', id),
                _ when part.StartsWith("text:", StringComparison.OrdinalIgnoreCase) => ('t', part[5..].Trim()),
                _ when part.StartsWith("tip:", StringComparison.OrdinalIgnoreCase) => ('p', part[4..].Trim()),
                _ => ('T', part),
            };
            if (value.Length == 0)
                throw new ArgumentException($"Empty selector part in '{text}'.");
            selector._parts.Add((kind, value, index));
        }
        return selector;
    }

    /// <summary>All matches of the last part (after the scopes); the first one, or the <c>[n]</c>th, is the target.</summary>
    public (List<Control> All, Control? Target) Resolve(Visual root)
    {
        Visual scope = root;
        for (int i = 0; i < _parts.Count; i++)
        {
            (char kind, string value, int? index) = _parts[i];
            List<Control> found = Match(Ui.Visible(scope), kind, value);
            Control? pick = index is { } n ? (n < found.Count ? found[n] : null) : found.FirstOrDefault();
            if (i == _parts.Count - 1)
                return (found, pick);
            if (pick is null)
                return ([], null);
            scope = pick;
        }
        return ([], null);
    }

    private static List<Control> Match(List<Control> controls, char kind, string value)
    {
        switch (kind)
        {
            case '#':
                return controls.Where(c => c.Name == value).ToList();
            case '@':
                return controls.Where(c => Ui.AutomationId(c) == value).ToList();
            case 't':
                var texts = controls.Where(c => c is TextBlock or TextBox)
                    .Select(c => (Control: c, Text: Ui.OwnText(c)?.Trim() ?? ""))
                    .ToList();
                var exact = texts.Where(t => t.Text == value).Select(t => t.Control).ToList();
                return exact.Count > 0
                    ? exact
                    : texts.Where(t => t.Text.Contains(value, StringComparison.OrdinalIgnoreCase)).Select(t => t.Control).ToList();
            case 'p':
                var tips = controls.Select(c => (Control: c, Tip: Ui.Tip(c) ?? "")).Where(t => t.Tip.Length > 0).ToList();
                var exactTip = tips.Where(t => t.Tip == value).Select(t => t.Control).ToList();
                return exactTip.Count > 0
                    ? exactTip
                    : tips.Where(t => t.Tip.Contains(value, StringComparison.OrdinalIgnoreCase)).Select(t => t.Control).ToList();
            default:
                return controls.Where(c => string.Equals(c.GetType().Name, value, StringComparison.OrdinalIgnoreCase)).ToList();
        }
    }

    [GeneratedRegex(@"\[(\d+)\]$")]
    private static partial Regex IndexSuffix();
}
