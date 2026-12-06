// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Headless;

// The real app (App.axaml, its themes) without real rendering, as in LinFan.App.UiTests.
[assembly: AvaloniaTestApplication(typeof(LinFan.EndToEnd.Tests.TestAppBuilder))]

namespace LinFan.EndToEnd.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<LinFan.App.App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true });
}
