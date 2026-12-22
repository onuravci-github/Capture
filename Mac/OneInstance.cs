using System.IO;
using Avalonia.Threading;

namespace Capture;

/// <summary>
/// One Capture per user. Finder brings a running app forward by itself; "open -n" and a second copy of the app don't. The first one
/// holds a lock file (macOS lets go of it however Capture ends); a later one leaves a file for the first and quits.
/// </summary>
static class OneInstance
{
    const int Locked = 35;   // EWOULDBLOCK on macOS; .NET hands it over as HResult
    static readonly string Signal = Path.Combine(AppPaths.Data, "open.signal");
    static FileStream held; static FileSystemWatcher watch;

    /// <param name="quiet">Started at login: never opens the window of a Capture that already runs.</param>
    public static bool First(bool quiet)
    {
        if (!OperatingSystem.IsMacOS()) return true;
        if (Lock()) { Take(); return true; }
        if (quiet) return false;
        try { File.WriteAllText(Signal, ""); } catch { return false; }
        // normally the first one takes the file at once; if it was just closing, this one takes its place
        for (int i = 0; i < 50; i++)
        {
            Thread.Sleep(100);
            if (!File.Exists(Signal)) return false;
            if (Lock()) { Take(); return true; }
        }
        return false;
    }

    static bool Lock()
    {
        try { held = new FileStream(Path.Combine(AppPaths.Data, "capture.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); return true; }
        catch (IOException e) when (e.HResult == Locked) { return false; }
        catch { return true; }   // a full disk must not keep Capture from starting
    }

    static bool Take() { try { if (!File.Exists(Signal)) return false; File.Delete(Signal); return true; } catch { return false; } }

    /// <summary>Calls back (on the UI thread) when Capture was started a second time.</summary>
    public static void Watch(Action open)
    {
        if (held == null) return;
        void Look() { if (Take()) Dispatcher.UIThread.Post(open); }
        try
        {
            watch = new FileSystemWatcher(AppPaths.Data, Path.GetFileName(Signal));
            watch.Created += (_, _) => Look(); watch.Changed += (_, _) => Look();
            watch.EnableRaisingEvents = true;
            Look();   // one that came while this Capture was still starting
        }
        catch (Exception e) { Log.Write("Second start: " + e.Message); }
    }
}
