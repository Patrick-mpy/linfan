// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using LinFan.App.Services;

namespace LinFan.GuiSim;

// Looking: window size and looks, the open windows, screenshots, the tree dump and reading properties.
internal sealed partial class Session
{
    private async Task<string> Size(double width, double height)
    {
        if (_screens.Target is not Window window)
            throw new CommandException("The target is no window (see 'windows').");
        // A window cannot be made smaller than its minimum - on a small screen the app lowers it (WindowPlacement), so
        // the simulator does the same; a size below it is what such a screen shows.
        string lowered = "";
        if (width < window.MinWidth || height < window.MinHeight)
        {
            lowered = string.Create(CultureInfo.InvariantCulture, $" (minimum {window.MinWidth:0}x{window.MinHeight:0} lowered, as on a small screen)");
            window.MinWidth = Math.Min(window.MinWidth, width);
            window.MinHeight = Math.Min(window.MinHeight, height);
        }
        window.Width = width;
        window.Height = height;
        await Settle();
        return string.Create(CultureInfo.InvariantCulture, $"{window.GetType().Name} client {window.ClientSize.Width:0}x{window.ClientSize.Height:0}{lowered}");
    }

    private async Task<string> Scale(double scale)
    {
        if (!Headless)
            throw new CommandException("scale works headless only - a real window has its screen's scaling.");
        if (scale is < 0.5 or > 4)
            throw new CommandException("scale: 0.5 to 4.");
        _screens.SetScale(scale);
        await Settle();
        return string.Create(CultureInfo.InvariantCulture, $"render scaling {scale}");
    }

    private async Task<string> Theme(string name, string? accent)
    {
        _stack.Settings.Theme = Parse<ThemeChoice>(name);
        if (accent is not null)
            _stack.Settings.Accent = Parse<AccentChoice>(accent);
        await Task.Delay(300); // the appearance is paced (PacedAction), as in the app
        await Settle();
        return $"theme {_stack.Settings.Theme}, accent {_stack.Settings.Accent}";
    }

    private async Task<string> Language(string name)
    {
        _stack.Settings.Language = name.ToLowerInvariant() switch
        {
            "en" or "english" => LanguageChoice.English,
            "de" or "german" => LanguageChoice.German,
            "system" => LanguageChoice.System,
            _ => throw new CommandException("lang en|de|system"),
        };
        await Settle();
        return $"language {_stack.Settings.Language}";
    }

    private string Windows()
    {
        IReadOnlyList<TopLevel> open = _screens.Open;
        TopLevel target = _screens.Target;
        for (int i = 0; i < open.Count; i++)
        {
            TopLevel t = open[i];
            string title = t is Window w ? Ui.Quote(w.Title ?? "") : "";
            string marks = (ReferenceEquals(t, _screens.Main) ? " main" : "") + (ReferenceEquals(t, target) ? " target" : "");
            Line(string.Create(CultureInfo.InvariantCulture,
                $"{i} {t.GetType().Name} {title} {t.ClientSize.Width:0}x{t.ClientSize.Height:0}{marks}"));
        }
        return $"{open.Count} open";
    }

    private string FocusCommand(string which)
    {
        TopLevel t = _screens.Focus(which);
        return $"target {t.GetType().Name}";
    }

    private async Task<string> Close(string? which)
    {
        TopLevel t = which is null ? _screens.Target : _screens.Find(which);
        if (ReferenceEquals(t, _screens.Main))
            throw new CommandException("That is the main window - 'quit' ends the run.");
        if (t is not Window window)
            throw new CommandException($"{t.GetType().Name} is no window - 'key Escape' closes a popup.");
        window.Close();
        await Settle();
        // A window may refuse (the assistant asks first): then it is still open.
        return _screens.Open.Contains(window)
            ? throw new CommandException($"{window.GetType().Name} did not close - it may ask first (see 'windows', 'tree').")
            : $"closed {window.GetType().Name}";
    }

    private async Task<string> Shot(string name, string? which)
    {
        TopLevel top = which is null ? _screens.Target : _screens.Find(which);
        await Settle();
        Directory.CreateDirectory(_options.Out);
        string file = Path.Combine(_options.Out, string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-')) + ".png");
        PixelSize size;
        if (Headless)
        {
            // The frame as rendered, popups (menus, flyouts, tooltips) included: headless draws them into their window.
            using WriteableBitmap frame = top.CaptureRenderedFrame() ?? throw new CommandException("No frame rendered yet.");
            frame.Save(file);
            size = frame.PixelSize;
        }
        else
        {
            double scaling = top.RenderScaling;
            size = PixelSize.FromSize(top.ClientSize, scaling);
            using var bitmap = new RenderTargetBitmap(size, new Vector(96 * scaling, 96 * scaling));
            bitmap.Render(top);
            bitmap.Save(file);
        }
        return $"{file} {size.Width}x{size.Height} {top.GetType().Name}";
    }

    private string Tree(string selector)
    {
        TopLevel top = _screens.Target;
        Visual root = top;
        if (selector.Length > 0)
            root = Selector.Parse(selector.Trim('"')).Resolve(top).Target ?? throw NoMatch(selector);
        // Suggestions count like the selectors do: over the whole target window, popups first.
        List<Control> all = Ui.Visible(top);
        int lines = 0;
        if (root is Control rc)
            Print(rc, 0);
        Walk(root, 1, false);
        return $"{lines} controls in {top.GetType().Name}";

        void Walk(Visual v, int depth, bool insideListed)
        {
            foreach (Visual child in v.GetVisualChildren())
            {
                if (!child.IsVisible || child.Opacity == 0)
                    continue;
                if (child is Control c && Ui.Listed(c, insideListed))
                {
                    Print(c, depth);
                    Walk(c, depth + 1, true);
                }
                else
                {
                    Walk(child, depth, insideListed);
                }
            }
        }

        void Print(Control c, int depth)
        {
            lines++;
            Line(new string(' ', 2 * depth) + Ui.Describe(c) + "  -> " + Suggest(c, all));
        }
    }

    /// <summary>A selector that finds <paramref name="c"/> from the target window: its name, id, text or type, indexed if needed.</summary>
    private static string Suggest(Control c, List<Control> all)
    {
        if (Ui.OwnName(c) is { } name)
            return Indexed("#" + name, all.Where(x => x.Name == name).ToList(), c);
        if (Ui.AutomationId(c) is { } id)
            return Indexed("@" + id, all.Where(x => Ui.AutomationId(x) == id).ToList(), c);
        Control? text = c is TextBlock or TextBox
            ? c
            : c.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.IsEffectivelyVisible && Ui.OwnText(t) is { Length: > 0 });
        if (text is not null && Ui.OwnText(text)?.Trim() is { Length: > 0 } s && !s.Contains(">>", StringComparison.Ordinal))
        {
            var same = all.Where(x => x is TextBlock or TextBox && Ui.OwnText(x)?.Trim() == s).ToList();
            return Indexed("text:" + s, same, text);
        }
        if (Ui.Tip(c) is { } tip && !tip.Contains(">>", StringComparison.Ordinal))
            return Indexed("tip:" + tip, all.Where(x => Ui.Tip(x) == tip).ToList(), c);
        string type = c.GetType().Name;
        return Indexed(type, all.Where(x => x.GetType().Name == type).ToList(), c);
    }

    private static string Indexed(string selector, List<Control> matches, Control c)
    {
        int i = matches.IndexOf(c);
        return matches.Count > 1 && i >= 0 ? $"{selector}[{i}]" : selector;
    }

    private string Get(List<string> args)
    {
        if (args.Count < 3)
            throw new CommandException("usage: get <selector> <property>");
        string property = args[^1];
        string selector = string.Join(' ', args.Skip(1).Take(args.Count - 2));
        return $"{property}={Read(selector, property)}";
    }

    private string Assert(List<string> args)
    {
        if (args.Count < 4)
            throw new CommandException("usage: assert <selector> <property> <value> (quote a selector with blanks)");
        string selector = args[1], property = args[2], expected = string.Join(' ', args.Skip(3));
        string actual = Read(selector, property);
        bool contains = expected.StartsWith('~'), lacks = expected.StartsWith('!');
        string want = contains || lacks ? expected[1..] : expected;
        bool pass = contains ? actual.Contains(want, StringComparison.OrdinalIgnoreCase)
            : lacks ? !actual.Contains(want, StringComparison.OrdinalIgnoreCase)
            : string.Equals(actual.Trim(), want.Trim(), StringComparison.OrdinalIgnoreCase)
              || double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out double a)
                 && double.TryParse(want, NumberStyles.Float, CultureInfo.InvariantCulture, out double b)
                 && Math.Abs(a - b) < 1e-6;
        return pass
            ? $"{selector} {property}={Ui.Quote(actual)}"
            : throw new CommandException($"assert failed: {selector} {property}={Ui.Quote(actual)}, expected {Ui.Quote(expected)}");
    }

    /// <summary>
    /// A property of the selector's target as text. Besides any public property by name: <c>count</c> (matches),
    /// <c>text</c> (what it reads), <c>enabled</c>, <c>visible</c> (on screen), <c>state</c> (checked, value...).
    /// </summary>
    private string Read(string selector, string property)
    {
        (List<Control> all, Control? target) = Selector.Parse(selector).Resolve(_screens.Target);
        if (property.Equals("count", StringComparison.OrdinalIgnoreCase))
            return all.Count.ToString(CultureInfo.InvariantCulture);
        if (target is null)
            throw NoMatch(selector);
        switch (property.ToLowerInvariant())
        {
            case "text": return Ui.Label(target);
            case "enabled": return Format(target.IsEffectivelyEnabled);
            case "visible": return Format(Ui.OnScreen(target) != default);
            case "state": return Ui.State(target) ?? "";
        }
        PropertyInfo prop = target.GetType().GetProperty(property,
                                BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                            ?? throw new CommandException($"{target.GetType().Name} has no property '{property}'.");
        return Format(prop.GetValue(target));
    }

    /// <summary>Says where it looked: a selector only searches the target window (a dialog over the main window).</summary>
    private CommandException NoMatch(string selector) =>
        new($"No match in {_screens.Target.GetType().Name} (the target window - see 'windows', 'focus'): {selector}");

    private static string Format(object? value) => value switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        double d => d.ToString("0.###", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static T Parse<T>(string name) where T : struct, Enum =>
        Enum.TryParse(name, ignoreCase: true, out T value) && Enum.IsDefined(value)
            ? value
            : throw new CommandException($"'{name}': one of {string.Join(", ", Enum.GetNames<T>())}.");
}
