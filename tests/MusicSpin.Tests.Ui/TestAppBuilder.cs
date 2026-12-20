using Avalonia;
using Avalonia.Headless;
using MusicSpin.Tests.Ui;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]
// Avalonia.Headless.XUnit runs all headless tests on one shared HeadlessUnitTestSession and the UI tests share
// process-global state (Application.Current, MotionScale.Current, UiTime's animation clock, RenderClock, and
// perf-marker listeners). Keep the whole UI test assembly serial in both Debug and Release.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace MusicSpin.Tests.Ui;

/// <summary>
/// The real app (its styles and resources) on the headless platform, drawn by Skia so frames can be captured, with the
/// bundled IBM Plex Sans as the default font so text renders the same on every OS, and an animation clock that only tests move.
/// </summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<MusicSpin.App.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false, ShouldRenderOnUIThread = true, UseSharedMouseDevice = false })
            .WithInterFont()
            .With(new Avalonia.Media.FontManagerOptions { DefaultFamilyName = "avares://MusicSpin/Assets/Fonts#IBM Plex Sans" })
            .With(MusicSpin.App.Program.Composition()) // as the app draws: separate dirty rectangles (#123)
            .AfterSetup(static _ => Harness.UiTime.FreezeAnimationClock());
}
