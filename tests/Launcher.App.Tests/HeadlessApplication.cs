using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;

[assembly: AvaloniaTestApplication(typeof(Launcher.App.Tests.HeadlessApplication))]

namespace Launcher.App.Tests;

public static class HeadlessApplication
{
    public static AppBuilder BuildAvaloniaApp()
    {
        // Real Skia drawing, so tests can inspect rendered pixels with CaptureRenderedFrame.
        return AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }
}
