// SPDX-License-Identifier: GPL-3.0-or-later

using System.Resources;
using Avalonia;
using Avalonia.Controls;
using LinFan.App.Services;

// Neutrale (Haupt-Assembly-)Resourcen sind Englisch: für en-Kulturen wird keine Satellite-Assembly
// gesucht, sondern direkt Strings.resx genutzt. Andere Kulturen fallen letztlich hierauf zurück.
[assembly: NeutralResourcesLanguage("en", UltimateResourceFallbackLocation.MainAssembly)]

namespace LinFan.App;

internal static class Program
{
    /// <summary>
    /// The activation endpoint this process owns, handed to <see cref="App"/> - the lifetime lives here
    /// because the guard has to be settled before Avalonia exists. Null in the headless test apps, which
    /// construct <see cref="App"/> without going through <see cref="Main"/>.
    /// </summary>
    internal static SingleInstanceGuard? Instance { get; private set; }

    // Avalonia erwartet einen STA-Thread; vor BuildAvaloniaApp keine Avalonia-Typen anfassen.
    [STAThread]
    public static void Main(string[] args)
    {
        // Single instance: a further launch only wakes the running GUI and exits. Decided before any
        // Avalonia type is touched, so a second start never flashes a window or a tray icon.
        using SingleInstanceGuard? guard =
            SingleInstanceGuard.AcquireOrActivate(SingleInstanceGuard.DefaultEndpoint());
        if (guard is null)
            return;

        Instance = guard;
        // Ends the process whatever a handler does - recorded at least, startup included. The handlers that let the GUI
        // keep running are installed by App, which has a window to tell the user in.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            GuiErrorLog.Default.Fatal("Process", "Unhandled exception - the GUI ends", e.ExceptionObject as Exception);
        // The main window closes when it goes to the tray, so its closing must not end the app: MainWindowHost asks for the
        // end itself (TryShutdown) when the user quits; logoff and setups ask the lifetime directly.
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
