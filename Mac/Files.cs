using System.Diagnostics;
using System.IO;

namespace Capture;

/// <summary>Opening files, folders and addresses the way Finder does, and finding Cutline.</summary>
public static class Files
{
    static bool Run(string exe, params string[] args)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try { var psi = new ProcessStartInfo(exe) { UseShellExecute = false }; foreach (var a in args) psi.ArgumentList.Add(a); using var p = Process.Start(psi); return true; }
        catch (Exception e) { Log.Write("open: " + e.Message); return false; }
    }

    public static void Open(string path) => Run("/usr/bin/open", "--", path);
    public static void OpenUrl(string url) => Run("/usr/bin/open", url);
    public static void Reveal(string path) => Run("/usr/bin/open", "-R", "--", path);
    public static void OpenFolder(string dir) { try { Directory.CreateDirectory(dir); Open(dir); } catch (Exception e) { Log.Write("open: " + e.Message); } }

    /// <summary>Runs a system tool and returns its output ("" if it can't run).</summary>
    public static async Task<(int exit, string output)> Tool(string exe, int timeoutMs, params string[] args)
    {
        if (!OperatingSystem.IsMacOS()) return (-1, "");
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, ""); }
            return (p.ExitCode, await o + await e);
        }
        catch { return (-1, ""); }
    }

    // ---------- clipboard ----------

    /// <summary>
    /// Copies a picture as PNG (keeps transparency). Given to macOS at once: Avalonia only promises it, and then there is nothing to
    /// paste after Capture has quit.
    /// </summary>
    public static async Task<bool> CopyPicture(Avalonia.Media.Imaging.Bitmap picture, Avalonia.Input.Platform.IClipboard clipboard)
    {
        bool direct = OperatingSystem.IsMacOS();
#if LOCAL_TESTS
        direct = false;   // never the real clipboard
#endif
        if (!direct) { if (clipboard == null) return false; await Avalonia.Input.Platform.ClipboardExtensions.SetBitmapAsync(clipboard, picture); return true; }
        using var ms = new System.IO.MemoryStream();
        picture.Save(ms, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        return MacNative.Put(ms.ToArray());
    }

    // ---------- other Creaps apps ----------

#if LOCAL_TESTS
    internal static string TestCutline;
#endif

    /// <summary>"X.app" with the bundle id "Creaps.X" in one of the Applications folders, otherwise null.</summary>
    static string Installed(string app, string id)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var dir in new[] { "/Applications", Path.Combine(home, "Applications") })
            try
            {
                // another program could have the same name
                var info = Path.Combine(dir, app, "Contents", "Info.plist");
                if (File.Exists(info) && File.ReadAllText(info).Contains(id)) return Path.Combine(dir, app);
            }
            catch { }
        return null;
    }

    /// <summary>Creaps Hub if it is installed (its menu item and button are only shown then).</summary>
    public static bool HubInstalled => Installed("Creaps Hub.app", "Creaps.Hub") != null;
    public static void OpenHub() => Run("/usr/bin/open", "-b", "Creaps.Hub");

    /// <summary>Cutline.app if the Mac version of Cutline is installed, otherwise null (then its buttons are not shown).</summary>
    public static string Cutline()
    {
#if LOCAL_TESTS
        if (TestCutline != null) return TestCutline;
#endif
        return Installed("Cutline.app", "Creaps.Cutline");
    }

    public static void OpenInCutline(string app, string file) => Run("/usr/bin/open", "-a", app, "--", file);
}
