// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace LinFan.GuiSim;

// Input: real pointer and key events through Avalonia's input pipeline (hit-testing, focus, disabled controls stay dead),
// headless only - a real window gets its input from the user's mouse.
internal sealed partial class Session
{
    /// <summary>
    /// Finds the selector's target, scrolls it into view and returns where a user would point at it: the middle of its
    /// visible part in its top level. Fails if something else is on top there (a popup, an overlay) or a modal dialog
    /// blocks its window - the user could not reach it either.
    /// </summary>
    private async Task<(TopLevel Top, Point At, Control Target, string Hit)> Aim(string selector)
    {
        RequireHeadless();
        (List<Control> all, Control? target) = Selector.Parse(selector).Resolve(_screens.Target);
        if (target is null)
            throw NoMatch(selector + (all.Count > 0 ? $" ({all.Count} matches, index out of range)" : ""));
        target.BringIntoView();
        await Settle();
        TopLevel top = TopLevel.GetTopLevel(target) ?? throw new CommandException("The target is not on screen.");
        if (top is Window w && w.OwnedWindows.FirstOrDefault(o => o.IsVisible) is { } modal)
            throw new CommandException($"{w.GetType().Name} is behind {modal.GetType().Name} - close it or 'focus' it first.");
        Rect r = Ui.OnScreen(target);
        if (r == default)
            throw new CommandException($"Not on screen even after scrolling: {Ui.Describe(target)}");
        Point at = r.Center;
        var hit = top.InputHitTest(at) as Visual;
        bool onTarget = hit is not null
                        && (ReferenceEquals(hit, target) || target.IsVisualAncestorOf(hit) || hit.IsVisualAncestorOf(target));
        if (!onTarget)
            throw new CommandException($"Covered at {Point(at)} by {(hit is Control hc ? Ui.Describe(hc) : hit?.GetType().Name ?? "nothing")}");
        string match = all.Count > 1 ? $" (1 of {all.Count} matches)" : "";
        string hitText = hit is Control h && !ReferenceEquals(h, target) ? $" hit {h.GetType().Name}" : "";
        return (top, at, target, match + hitText);
    }

    private async Task<string> Click(string selector, MouseButton button, int count)
    {
        (TopLevel top, Point at, Control target, string hit) = await Aim(selector);
        string before = Ui.Describe(target);
        bool enabled = target.IsEffectivelyEnabled; // a click that starts something may disable the button itself
        top.MouseMove(at);
        for (int i = 0; i < count; i++)
        {
            top.MouseDown(at, button);
            top.MouseUp(at, button);
        }
        await Settle();
        string disabled = enabled ? "" : " - it was disabled, the click did nothing";
        return $"{before} at {Point(at)}{hit}{disabled}";
    }

    private async Task<string> ClickAt(double x, double y)
    {
        RequireHeadless();
        TopLevel top = _screens.Target;
        var at = new Point(x, y);
        string hit = top.InputHitTest(at) is Control c ? Ui.Describe(c) : "nothing";
        top.MouseMove(at);
        top.MouseDown(at, MouseButton.Left);
        top.MouseUp(at, MouseButton.Left);
        await Settle();
        return $"{Point(at)} in {top.GetType().Name} hit {hit}";
    }

    private async Task<string> Hover(string selector)
    {
        (TopLevel top, Point at, Control target, string hit) = await Aim(selector);
        top.MouseMove(at);
        await Settle();
        return $"{Ui.Describe(target)} at {Point(at)}{hit} (a tooltip needs a 'wait 1000' to show)";
    }

    private async Task<string> Drag(List<string> args)
    {
        if (args.Count < 4)
            throw new CommandException("usage: drag <selector> <dx> <dy>");
        double dx = Number(args[^2]), dy = Number(args[^1]);
        (TopLevel top, Point at, Control target, string hit) = await Aim(string.Join(' ', args.Skip(1).Take(args.Count - 3)));
        top.MouseMove(at);
        top.MouseDown(at, MouseButton.Left);
        const int Steps = 10;
        for (int i = 1; i <= Steps; i++)
        {
            top.MouseMove(new Point(at.X + dx * i / Steps, at.Y + dy * i / Steps), RawInputModifiers.LeftMouseButton);
            await Task.Delay(10);
        }
        var end = new Point(at.X + dx, at.Y + dy);
        top.MouseUp(end, MouseButton.Left);
        await Settle();
        return $"{Ui.Describe(target)} from {Point(at)} to {Point(end)}{hit}";
    }

    private async Task<string> Scroll(List<string> args)
    {
        if (args.Count < 3)
            throw new CommandException("usage: scroll <selector> <notches> (negative = down)");
        double notches = Number(args[^1]);
        RequireHeadless();
        string selector = string.Join(' ', args.Skip(1).Take(args.Count - 2));
        Control target = Selector.Parse(selector).Resolve(_screens.Target).Target ?? throw NoMatch(selector);
        TopLevel top = TopLevel.GetTopLevel(target)!;
        Rect r = Ui.OnScreen(target);
        if (r == default)
            throw new CommandException($"Not on screen: {Ui.Describe(target)}");
        top.MouseMove(r.Center);
        top.MouseWheel(r.Center, new Vector(0, notches));
        await Settle();
        return $"{Ui.Describe(target)} by {notches.ToString(CultureInfo.InvariantCulture)}";
    }

    private async Task<string> TypeText(string text)
    {
        RequireHeadless();
        TopLevel top = _screens.Target;
        top.KeyTextInput(text);
        await Settle();
        string focused = top.FocusManager?.GetFocusedElement() is Control c ? Ui.Describe(c) : "nothing focused";
        return $"{text.Length} characters into {focused}";
    }

    private async Task<string> Key(string gesture)
    {
        RequireHeadless();
        string[] parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            throw new CommandException("usage: key <gesture>, e.g. Ctrl+S, Escape, Shift+Tab");
        RawInputModifiers mods = RawInputModifiers.None;
        foreach (string m in parts[..^1])
        {
            mods |= m.ToLowerInvariant() switch
            {
                "ctrl" or "control" => RawInputModifiers.Control,
                "shift" => RawInputModifiers.Shift,
                "alt" => RawInputModifiers.Alt,
                "meta" or "win" or "cmd" => RawInputModifiers.Meta,
                _ => throw new CommandException($"Unknown modifier '{m}'."),
            };
        }
        string name = parts[^1];
        Key key = name.ToLowerInvariant() switch
        {
            "esc" => Avalonia.Input.Key.Escape,
            "del" => Avalonia.Input.Key.Delete,
            "pgup" => Avalonia.Input.Key.PageUp,
            "pgdn" => Avalonia.Input.Key.PageDown,
            _ when name.Length == 1 && char.IsDigit(name[0]) => Avalonia.Input.Key.D0 + (name[0] - '0'),
            _ when Enum.TryParse(name, ignoreCase: true, out Key k) => k,
            _ => throw new CommandException($"Unknown key '{name}'."),
        };
        string? symbol = name.Length == 1 ? (mods.HasFlag(RawInputModifiers.Shift) ? name.ToUpperInvariant() : name.ToLowerInvariant()) : null;
        TopLevel top = _screens.Target;
        top.KeyPress(key, mods, PhysicalKey.None, symbol);
        top.KeyRelease(key, mods, PhysicalKey.None, symbol);
        await Settle();
        return $"{gesture} to {top.GetType().Name}";
    }

    private void RequireHeadless()
    {
        if (!Headless)
            throw new CommandException("Input commands work headless only - with --window, use the mouse.");
    }

    private static string Point(Point p) => string.Create(CultureInfo.InvariantCulture, $"({p.X:0},{p.Y:0})");
}
