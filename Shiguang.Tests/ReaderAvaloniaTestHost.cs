using Avalonia;
using Avalonia.Headless;

namespace Shiguang.Tests;

/// <summary>
/// One-time Avalonia platform setup for the reader layout tests: the
/// headless platform with the REAL Skia text stack — the same setup
/// as the spike's LayoutProbe, so measured line tables in tests
/// reflect the text stack the app ships with, not a stub font.
/// </summary>
internal static class ReaderAvaloniaTestHost
{
    private static readonly object Gate = new();
    private static bool _initialized;

    public static void EnsureInitialized()
    {
        lock (Gate)
        {
            if (_initialized)
            {
                return;
            }

            AppBuilder.Configure<ReaderTestApp>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .SetupWithoutStarting();
            _initialized = true;
        }
    }

    private sealed class ReaderTestApp : Application
    {
    }
}
