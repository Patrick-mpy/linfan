// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace LinFan.GuiSim;

/// <summary>What the simulator reads off the visual tree: visible controls, their text and where they are on screen.</summary>
internal static class Ui
{
    /// <summary>
    /// Every visible control under <paramref name="root"/>, those in an open popup (menu, flyout, tooltip) first, then in
    /// tree order - the order selectors count in. A control scrolled out of view is in the list; one in a collapsed
    /// part, an unselected tab or a closed popup is not.
    /// </summary>
    public static List<Control> Visible(Visual root)
    {
        var popup = new List<Control>();
        var rest = new List<Control>();
        Walk(root, false);
        popup.AddRange(rest);
        return popup;

        void Walk(Visual v, bool inPopup)
        {
            foreach (Visual child in v.GetVisualChildren())
            {
                if (!child.IsVisible || child.Opacity == 0)
                    continue;
                bool p = inPopup || child is OverlayPopupHost or PopupRoot;
                if (child is Control c)
                    (p ? popup : rest).Add(c);
                Walk(child, p);
            }
        }
    }

    /// <summary>A control's own text: a text block's, a text box's, a string content or header; else <c>null</c>.</summary>
    public static string? OwnText(Control c) => c switch
    {
        AccessText a => StripAccessKey(a.Text),
        TextBlock t => t.Text ?? t.Inlines?.Text,
        TextBox t => t.Text,
        ContentControl { Content: string s } => s,
        HeaderedContentControl { Header: string s } => s,
        HeaderedItemsControl { Header: string s } => s,
        ContentPresenter { Content: string s } => s,
        _ => null,
    };

    /// <summary>The text a user reads on a control: its own, or the text blocks inside it (a button's label).</summary>
    public static string Label(Control c)
    {
        if (OwnText(c) is { Length: > 0 } own)
            return Squash(own);
        IEnumerable<string> parts = c.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible)
            .Select(t => OwnText(t))
            .OfType<string>()
            .Where(s => s.Length > 0)
            .Distinct();
        return Squash(string.Join(" | ", parts));
    }

    /// <summary>The part of <paramref name="c"/> that is on screen, in its top level's coordinates; empty if none.</summary>
    public static Rect OnScreen(Control c)
    {
        if (TopLevel.GetTopLevel(c) is not { } top || c.TranslatePoint(default, top) is not { } origin)
            return default;
        var rect = new Rect(origin, c.Bounds.Size);
        for (Visual? v = c.GetVisualParent(); v is not null && v != top; v = v.GetVisualParent())
        {
            if (!v.ClipToBounds || v.TranslatePoint(default, top) is not { } at)
                continue;
            rect = rect.Intersect(new Rect(at, v.Bounds.Size));
        }
        rect = rect.Intersect(new Rect(top.ClientSize));
        return rect.Width > 0 && rect.Height > 0 ? rect : default;
    }

    /// <summary>A control's tooltip or accessible name - the label an icon button has.</summary>
    public static string? Tip(Control c) =>
        ToolTip.GetTip(c) is string { Length: > 0 } tip ? Squash(tip)
        : AutomationProperties.GetName(c) is { Length: > 0 } name ? Squash(name)
        : null;

    public static string? AutomationId(Control c) => AutomationProperties.GetAutomationId(c) is { Length: > 0 } id ? id : null;

    /// <summary>The name a view gave the control - not one of a control template's parts (PART_…, border…).</summary>
    public static string? OwnName(Control c) => c.Name is { Length: > 0 } n && c.TemplatedParent is null ? n : null;

    /// <summary>One line about a control: type, name, automation id, text, place and state.</summary>
    public static string Describe(Control c)
    {
        var parts = new List<string> { c.GetType().Name };
        if (OwnName(c) is { } name)
            parts.Add("#" + name);
        if (AutomationId(c) is { } id)
            parts.Add("@" + id);
        string label = Label(c);
        if (label.Length > 0)
            parts.Add(Quote(label.Length > 80 ? label[..77] + "..." : label));
        if (Tip(c) is { } tip && tip != label)
            parts.Add("tip=" + Quote(tip.Length > 60 ? tip[..57] + "..." : tip));
        Rect r = OnScreen(c);
        parts.Add(r == default
            ? "offscreen"
            : string.Create(CultureInfo.InvariantCulture, $"[{r.X:0},{r.Y:0} {r.Width:0}x{r.Height:0}]"));
        if (!c.IsEffectivelyEnabled)
            parts.Add("disabled");
        if (State(c) is { } state)
            parts.Add(state);
        return string.Join(' ', parts);
    }

    /// <summary>The state worth seeing at a glance: checked, selected, expanded, a slider's value.</summary>
    public static string? State(Control c) => c switch
    {
        ToggleSwitch s => s.IsChecked == true ? "on" : "off",
        ToggleButton t => t.IsChecked switch { true => "checked", false => "unchecked", null => "indeterminate" },
        Expander e => e.IsExpanded ? "expanded" : "collapsed",
        RangeBase r => string.Create(CultureInfo.InvariantCulture, $"value={r.Value:0.##}"),
        ListBoxItem { IsSelected: true } or TabItem { IsSelected: true } => "selected",
        MenuItem { IsChecked: true } => "checked",
        _ => null,
    };

    /// <summary>Whether the tree dump lists the control: input controls, named ones and text not inside one of those.</summary>
    public static bool Listed(Control c, bool insideListed) =>
        OwnName(c) is not null || AutomationId(c) is not null
        || c is Button or ToggleButton or RangeBase or TextBox or ComboBox or ListBoxItem or TabItem or MenuItem
            or Expander or NumericUpDown
        || !insideListed && c is TextBlock && OwnText(c) is { Length: > 0 };

    public static string Quote(string s) => "\"" + s.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string Squash(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string? StripAccessKey(string? text) =>
        text?.Replace("__", "\u0001", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal)
            .Replace('\u0001', '_');
}
