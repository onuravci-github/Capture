using Avalonia;

namespace Capture;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // whatever ends the app must be in log.txt: a menu bar app that vanishes shows nothing
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("Error: the app ends: " + e.ExceptionObject);
#if LOCAL_TESTS
        if (args.Contains("--fakehelper")) return FakeHelper.Run();
#endif
        Loc.Init(Settings.Load().Language);
#if LOCAL_TESTS
        if (MacTests.TryRun(args, out int code)) return code;
#endif
        if (!OneInstance.First(quiet: args.Contains(App.ArgTray))) return 0;
        return Build().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>No Dock icon: Capture lives in the menu bar, and only such apps may put their windows over another app's full screen.</summary>
    public static AppBuilder Build() => AppBuilder.Configure<App>().UsePlatformDetect().With(new MacOSPlatformOptions { ShowInDock = false });
}
