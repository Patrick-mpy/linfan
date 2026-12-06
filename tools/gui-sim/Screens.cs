// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;

namespace LinFan.GuiSim;

/// <summary>
/// The open top levels in the order they opened: the main window, dialogs (the setup assistant, confirmations) and - with
/// <c>--window</c> - popups, which are top levels of their own there (headless they are drawn inside their window).
/// Commands act on the <see cref="Target"/>: the last one opened that is still open, unless <c>focus</c> picked one.
/// </summary>
internal sealed class Screens
{
    private readonly List<TopLevel> _open = new();
    private readonly bool _headless;
    private TopLevel? _focus;
    private double _scale = 1;

    public Screens(Window main, bool headless)
    {
        Main = main;
        _headless = headless;
        _open.Add(main);
        Control.LoadedEvent.AddClassHandler<TopLevel>(OnLoaded);
    }

    public Window Main { get; }

    public IReadOnlyList<TopLevel> Open => _open.Where(t => t.IsVisible).ToList();

    public TopLevel Target => _focus is { IsVisible: true } f && _open.Contains(f) ? f : Open.LastOrDefault() ?? Main;

    /// <summary>Picks the target: an index of <see cref="Open"/>, a type name, <c>main</c>, or <c>auto</c> (the last).</summary>
    public TopLevel Focus(string which)
    {
        if (which == "auto")
        {
            _focus = null;
            return Target;
        }
        _focus = Find(which);
        return _focus;
    }

    public TopLevel Find(string which)
    {
        IReadOnlyList<TopLevel> open = Open;
        if (which == "main")
            return Main;
        if (int.TryParse(which, out int i))
            return i >= 0 && i < open.Count ? open[i] : throw new CommandException($"No window {i} (see 'windows').");
        return open.LastOrDefault(t => string.Equals(t.GetType().Name, which, StringComparison.OrdinalIgnoreCase))
            ?? throw new CommandException($"No open window '{which}' (see 'windows').");
    }

    /// <summary>The render scaling of every window, now and opened later (headless only: a real window has the screen's).</summary>
    public void SetScale(double scale)
    {
        _scale = scale;
        foreach (TopLevel t in _open)
            t.SetRenderScaling(scale);
    }

    private void OnLoaded(TopLevel top, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, top))
            return;
        _open.Remove(top); // a popup opened again is on top again
        _open.Add(top);
        if (top is Window w)
            w.Closed += (_, _) => _open.Remove(w);
        if (_headless && _scale != 1)
            top.SetRenderScaling(_scale);
    }
}
