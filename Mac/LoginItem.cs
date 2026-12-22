using System.IO;
using System.Security;

namespace Capture;

/// <summary>"Start at login": a launch agent in the user's Library, written and removed only by this switch.</summary>
public static class LoginItem
{
    static string File_ => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", AppPaths.AppId + ".plist");
    static Settings S => App.Me.S;

    /// <summary>"/Applications/Capture.app", or null when not running from an Applications folder (disk image, Downloads, development).</summary>
    public static string Bundle
    {
        get
        {
            var b = AppContext.BaseDirectory; int i = b.IndexOf(".app/", StringComparison.Ordinal);
            return OperatingSystem.IsMacOS() && i > 0 && b.Contains("/Applications/") && !b.Contains("/AppTranslocation/") ? b[..(i + 4)] : null;
        }
    }
    public static bool Installed => Bundle != null;

    // Through "open", so that Capture is a normal app and no job of launchd: launchd would end the update helper together with it,
    // and macOS asks for the permissions in the name of the app it opened.
    static string Plist => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0"><dict>
          <key>Label</key><string>{AppPaths.AppId}</string>
          <key>ProgramArguments</key><array><string>/usr/bin/open</string><string>-g</string><string>-a</string><string>{SecurityElement.Escape(Bundle)}</string><string>--args</string><string>{App.ArgTray}</string></array>
          <key>RunAtLoad</key><true/>
          <key>AbandonProcessGroup</key><true/>
          <key>AssociatedBundleIdentifiers</key><string>{AppPaths.AppId}</string>
        </dict></plist>
        """;

    public static bool On => OperatingSystem.IsMacOS() && File.Exists(File_);

    /// <summary>Only an installed Capture can be switched on: the disk image and Downloads give it a path that is gone tomorrow.</summary>
    public static bool Set(bool on)
    {
        if (!OperatingSystem.IsMacOS() || on && !Installed) return false;
        try
        {
            if (on)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File_));
                File.WriteAllText(File_, Plist);
                // it may have been switched off in launchd before, and that outlives the file
                _ = Files.Tool("/bin/launchctl", 10_000, "enable", $"gui/{MacSystem.UserId}/{AppPaths.AppId}");
            }
            else File.Delete(File_);
            S.LoginDefaultDone = true; S.Save();
            return true;
        }
        catch (Exception e) { Log.Write("Start at login: " + e.Message); return false; }
    }

    /// <summary>
    /// At every start: like on Windows, Capture is ready after each login until the user says otherwise. This waits for the first start
    /// from Applications, because many people open the app inside the disk image first. An existing file follows Capture to its new place.
    /// </summary>
    public static void AtStart()
    {
        if (AppPaths.Override != null || !Installed) return;
        try
        {
            if (!File.Exists(File_)) { if (!S.LoginDefaultDone) Set(true); return; }
            if (File.ReadAllText(File_) != Plist) File.WriteAllText(File_, Plist);
            if (!S.LoginDefaultDone) { S.LoginDefaultDone = true; S.Save(); }
        }
        catch (Exception e) { Log.Write("Start at login: " + e.Message); }
    }
}
