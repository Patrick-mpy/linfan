// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.App.Views;

namespace LinFan.App;

public partial class App : Application
{
    private SettingsController? _appearance; // whose theme and accent are on screen (ApplyAppearance)
    private readonly ResourceSlot _accentSlot = new(); // the accent override on screen (ApplyAppearance)

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // After the themes' dictionaries, so its keys win - for good: only its content changes.
        Resources.MergedDictionaries.Add(_accentSlot);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Before any window, in every lifetime (the headless UI tests too): windows carry the class of the theme they show,
        // and on Windows a title bar in its variant.
        WindowThemeClasses.AttachAll();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // MVC: the view gets its controller as DataContext.
            var controller = new MainController();
            InstallErrorBarrier(controller);

            // The saved language, theme and accent apply before the window first draws; later changes follow - the
            // appearance paced: re-theming every window takes some 20-40 ms once all views are built (headless, with
            // the text laid out again), and a colour dragged through the picker asks for it on nearly every pointer
            // move. Paced, the colour still follows live and the window stays usable.
            ApplyCulture(controller.Settings.Language);
            ApplyAppearance(controller.Settings);
            var appearance = new PacedAction(() => ApplyAppearance(controller.Settings));
            controller.Settings.PropertyChanged += (_, e) =>
            {
                // The own colour only matters while it is the chosen accent.
                if (e.PropertyName is nameof(SettingsController.Theme) or nameof(SettingsController.Accent)
                    || e.PropertyName == nameof(SettingsController.AccentCustom) && controller.Settings.Accent == AccentChoice.Custom)
                    appearance.Request();
                else if (e.PropertyName == nameof(SettingsController.Language))
                    ApplyCulture(controller.Settings.Language);
            };

            // The window comes and goes with the tray; the app ends only through TryShutdown (Program: explicit shutdown).
            var host = new MainWindowHost(controller, w => desktop.MainWindow = w, () => desktop.TryShutdown());
            host.TrayAvailable = TrySetupTray(host);

            // --minimized (the start at login): with a tray no window at all until one is asked for. Without a tray backend
            // a window in the tray could not be reached again - then it only starts minimized.
            if (desktop.Args?.Contains(IAutostart.MinimizedArg) == true && host.TrayAvailable)
            {
                host.StartInTray();
            }
            else
            {
                MainWindow window = host.GetOrCreate(); // the lifetime shows it after this method
                if (desktop.Args?.Contains(IAutostart.MinimizedArg) == true)
                    window.WindowState = WindowState.Minimized;
            }

            // Further launches (desktop icon, start menu, autostart) do not start a second GUI - they
            // reach this instance instead, which shows itself, including back out of the tray.
            Program.Instance?.ListenForActivation(() => Dispatcher.UIThread.Post(host.Show));

            // One update check (GitHub release), after the window setup - best effort and quiet.
            controller.BeginUpdateCheck();

            // First start of a new user: the start at login, where the installer used to set it up (Windows).
            controller.ProgramSettings.SeedAutostart();

            // Quitting - asked for by the host (Quit in the tray, or the window closed for good; it calls TryShutdown, which
            // asks here first - never Shutdown(), which would skip this) or by the system (logoff, shutdown, or a setup
            // closing the app through the Restart Manager): an open window really closes - going to the tray would refuse
            // the system's request.
            desktop.ShutdownRequested += (_, _) => host.PrepareForShutdown();
            // Only once the app really ends - the lifetime may still refuse after asking: no appearance runs any more and
            // the controllers wind down - the poll loop stops cleanly, an own colour still waiting for its rest is written.
            desktop.Exit += (_, _) =>
            {
                appearance.Dispose();
                controller.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// An exception nobody caught on the UI thread would end the GUI - with the user's unsaved edits; the fans are the
    /// daemon's either way. Instead it is recorded and the user told, since a view may be left half updated. A task
    /// nobody awaited only surfaces when the GC finalizes it, often unrelated to anything on screen and possibly inside
    /// a library (D-Bus, tray): recorded, no notice. What ends the process anyway is recorded in <see cref="Program"/>.
    /// </summary>
    private static void InstallErrorBarrier(MainController controller)
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            e.Handled = true;
            controller.ReportUnhandled(e.Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            e.SetObserved();
            controller.RecordError("Task", "Unobserved task exception", e.Exception);
        };
    }

    /// <summary>
    /// Puts theme and accent colour on screen: the theme variant, the accent tokens after the theme dictionaries, the
    /// accent of Fluent's palettes (<see cref="AccentResources"/>) and, back to the settings, which theme that is - for
    /// "System" the OS decides, also later on.
    /// </summary>
    internal void ApplyAppearance(SettingsController settings)
    {
        // Built in full before anything changes, so a tint that cannot be built leaves the app as it was, never without
        // its theme. It starts from the themes' own resources, never from the tint on screen.
        ResourceDictionary? accentOverride = AccentResources.Build(settings.Accent, settings.AccentCustom,
            [.. Resources.MergedDictionaries.Where(d => !ReferenceEquals(d, _accentSlot))]);

        if (_appearance is null)
            ActualThemeVariantChanged += OnActualThemeVariantChanged;
        _appearance = settings;
        _accentSlot.Show(accentOverride);

        (Color light, Color dark) = AccentResources.FluentAccents(settings.Theme, settings.Accent, settings.AccentCustom);
        FluentTheme fluent = Styles.OfType<FluentTheme>().Single();
        fluent.Palettes[ThemeVariant.Light].Accent = light;
        fluent.Palettes[ThemeVariant.Dark].Accent = dark;

        RequestedThemeVariant = ThemeVariantMap.ToVariant(settings.Theme);
        settings.ActiveTheme = ThemeVariantMap.Concrete(ActualThemeVariant);
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        if (_appearance is not null)
            _appearance.ActiveTheme = ThemeVariantMap.Concrete(ActualThemeVariant);
    }

    private static void ApplyCulture(LanguageChoice choice) =>
        Localizer.Instance.SetLanguage(choice);

    /// <summary>
    /// Creates the tray icon in code - not in App.axaml, which the headless test app loads too. Returns whether there is
    /// one: on desktops without a tray backend creating it fails, the app runs without a tray and "minimize to tray" does
    /// not apply (the window closes the app).
    /// </summary>
    private bool TrySetupTray(MainWindowHost host)
    {
        try
        {
            var show = new NativeMenuItem(Localizer.Instance["Tray.ShowWindow"]);
            show.Click += (_, _) => host.Show();
            var quit = new NativeMenuItem(Localizer.Instance["Tray.Quit"]);
            quit.Click += (_, _) => host.Quit();

            // The tray menu is built once; its labels follow a language change.
            Localizer.Instance.PropertyChanged += (_, _) =>
            {
                show.Header = Localizer.Instance["Tray.ShowWindow"];
                quit.Header = Localizer.Instance["Tray.Quit"];
            };

            var menu = new NativeMenu();
            menu.Items.Add(show);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(quit);

            var tray = new TrayIcon
            {
                Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LinFan.App/Assets/icon.png"))),
                ToolTipText = "LinFan",
                Menu = menu,
            };
            tray.Clicked += (_, _) => host.Show();

            TrayIcon.SetIcons(this, new TrayIcons { tray });
            return true;
        }
        catch
        {
            // No tray backend (e.g. no StatusNotifier) - run on without a tray.
            return false;
        }
    }
}
