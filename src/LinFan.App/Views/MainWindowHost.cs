// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using LinFan.App.Controllers;

namespace LinFan.App.Views;

/// <summary>
/// The main window's lifetime, which is not the app's. With a tray the window closes when it goes there and a new one is
/// built when it comes back: a hidden window kept every control it had built (measured on Windows with every area opened,
/// 2026-11-25: ~290 MB private shown, ~247 MB hidden, ~156 MB closed and collected). The controller outlives every
/// window, and with it unsaved edits, the open area and the settings page; scroll positions and expanded sections do not.
/// </summary>
internal sealed class MainWindowHost
{
    /// <summary>
    /// How long after the window went to the tray its memory is collected. A closed window frees nothing by itself - in
    /// the tray the app allocates too little for a full collection to come. Not at once: the window is let go of only
    /// with a later frame.
    /// </summary>
    private static readonly TimeSpan MemoryReleaseDelay = TimeSpan.FromSeconds(2);

    private readonly MainController _controller;
    private readonly Func<MainWindow> _create;
    private readonly Action<MainWindow?> _mainWindowChanged;
    private readonly Action _shutdown;
    private readonly Action _releaseMemory;
    private readonly TimeSpan _releaseDelay;
    private readonly DelayedAction _release = new();
    private MainWindow? _window;
    // A window is being built. Building one lets the dispatcher run, and the first one after a start takes long enough for
    // a double click on the tray icon to ask again before there is a window to find - that built a second window on the
    // same controller (Windows, 2026-11-28).
    private bool _building;
    private bool _quitAfterBuild; // "Quit" chosen while the window was built - carried out once it is there
    private bool _shuttingDown; // the app is already ending: a window closing now is part of it, not a reason to end it

    /// <param name="mainWindowChanged">The lifetime's main window follows the window there is, or none.</param>
    /// <param name="shutdown">Asks the lifetime to end the app (<c>TryShutdown</c>, never <c>Shutdown</c>).</param>
    public MainWindowHost(MainController controller, Action<MainWindow?> mainWindowChanged, Action shutdown)
        : this(controller, mainWindowChanged, shutdown, () => new MainWindow(controller), ReleaseMemory, MemoryReleaseDelay)
    {
    }

    /// <summary>Test seam: the window factory (a test's settings store) and the memory release with its delay.</summary>
    internal MainWindowHost(MainController controller, Action<MainWindow?> mainWindowChanged, Action shutdown,
        Func<MainWindow> create, Action releaseMemory, TimeSpan releaseDelay)
    {
        _controller = controller;
        _mainWindowChanged = mainWindowChanged;
        _shutdown = shutdown;
        _create = create;
        _releaseMemory = releaseMemory;
        _releaseDelay = releaseDelay;
    }

    /// <summary>A tray icon exists. Without one the window never goes to the tray - it could not come back.</summary>
    public bool TrayAvailable { get; set; }

    /// <summary>A start in the tray (<c>--minimized</c>): no window until one is asked for, and nothing polled for it.</summary>
    public void StartInTray() => _controller.SetWindowHidden(true);

    /// <summary>The window, built if there is none - not shown: the lifetime shows the first one itself.</summary>
    public MainWindow GetOrCreate()
    {
        if (_window is not null)
            return _window;
        MainWindow window;
        _building = true;
        try
        {
            window = _create();
        }
        finally
        {
            _building = false;
        }
        window.TrayAvailable = TrayAvailable;
        window.Closed += (_, _) => OnClosed(window);
        _window = window;
        _release.Cancel();
        _mainWindowChanged(window);
        if (_quitAfterBuild)
        {
            _quitAfterBuild = false;
            Dispatcher.UIThread.Post(Quit); // after the caller showed it: the normal quit, with its prompt for unsaved edits
        }
        return window;
    }

    /// <summary>Shows the window - out of the tray, out of the taskbar, or from behind others.</summary>
    public void Show()
    {
        if (_building)
            return; // the call building the window shows it
        MainWindow window = GetOrCreate();
        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>"Quit" from the tray. Unsaved edits still get their prompt - in a window built for it if there is none.</summary>
    public void Quit()
    {
        if (_building)
        {
            _quitAfterBuild = true; // nothing to close yet
            return;
        }
        if (_window is null && !_controller.Editor.HasUnsavedChanges)
        {
            _shutdown();
            return;
        }
        if (_window is null)
            Show();
        _window!.RequestQuit();
    }

    /// <summary>
    /// The app is ending - asked for by the system or by this host: an open window closes without asking (see
    /// <see cref="MainWindow.PrepareForShutdown"/>).
    /// </summary>
    public void PrepareForShutdown()
    {
        _shuttingDown = true;
        _release.Cancel();
        _window?.PrepareForShutdown();
    }

    // The controller hears of the window going through IsVisible (MainWindow), which a close sets false too.
    private void OnClosed(MainWindow window)
    {
        if (!ReferenceEquals(window, _window))
            return;
        _window = null;
        _mainWindowChanged(null);
        if (_shuttingDown)
            return; // the lifetime closes the window on its way out - a second request would throw
        if (!window.ReleasedToTray)
        {
            // Posted: Closed comes before the lifetime lets go of the window (Avalonia 12.0.4), so a shutdown asked
            // for from here still finds it open and is refused - the process would stay behind without a window.
            Dispatcher.UIThread.Post(_shutdown);
            return;
        }
        _release.Schedule(_releaseDelay, _releaseMemory); // a window built in the meantime cancels it
    }

    // Compacting, and giving back what it frees: nothing in the tray needs the memory soon.
    private static void ReleaseMemory()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        // glibc keeps what the window's native side freed (Skia, fonts) for the next malloc instead of giving it back;
        // only a trim returns it to the system.
        if (OperatingSystem.IsLinux())
        {
            try
            {
                MallocTrim(0);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // A C library without malloc_trim (musl): the collection above is all there is.
            }
        }
    }

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);
}
