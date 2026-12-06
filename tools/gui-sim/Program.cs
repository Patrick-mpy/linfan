// SPDX-License-Identifier: GPL-3.0-or-later

// The GUI simulator: the real LinFan GUI (main window, controllers, IPC client) against the real daemon loop on fake
// hardware, driven by commands and looked at through screenshots - see README.md here. Never touches a real fan: no
// hardware backend, no installed daemon, an IPC endpoint of its own.

using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

namespace LinFan.GuiSim;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        SimOptions options;
        try
        {
            options = SimOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(SimOptions.Usage);
            return 64;
        }
        if (options.PrintScenario is { } name)
        {
            Console.WriteLine(Scenario.Load(name).ToJson());
            return 0;
        }

        // UTF-8 both ways, whatever the console's code page: selectors and answers carry "…", "°C", "›".
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        // Fixed, so numbers read the same on every machine; 'lang' switches the GUI's language as the app does.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = new CultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = new CultureInfo("en");

        // App without a lifetime: its own start-up (a controller on the real endpoint, the tray, autostart, the update
        // check) only runs under the desktop lifetime, which the simulator never starts.
        AppBuilder builder = AppBuilder.Configure<LinFan.App.App>().WithInterFont();
        builder = options.Window
            ? builder.UsePlatformDetect()
            : builder.UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
        builder.SetupWithoutStarting();

        using var done = new CancellationTokenSource();
        int exit = 1;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                exit = await Session.RunAsync(options);
            }
            finally
            {
                done.Cancel();
            }
        });
        // Headless nothing renders on its own: a frame every 16 ms, as a screen would.
        DispatcherTimer? frames = options.Window
            ? null
            : new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render,
                (_, _) => AvaloniaHeadlessPlatform.ForceRenderTimerTick());
        frames?.Start();
        Dispatcher.UIThread.MainLoop(done.Token);
        frames?.Stop();
        return exit;
    }
}
