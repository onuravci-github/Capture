using System.IO;
using System.Text.Json;
#if !MAC
using System.Windows.Input;
#endif

namespace Capture;

public class Settings
{
    // Source: all | screen | window | region | audio
    public string Source { get; set; } = "screen";
    public string ScreenDevice { get; set; } = "";
    public int Fps { get; set; } = 30;
    public bool DrawMouse { get; set; } = true;
    public string Encoder { get; set; } = "auto"; // auto | x264 | nvenc | amf | qsv

    public bool Mic { get; set; } = true;
    public string MicDevice { get; set; } = "";   // "" = default
    public bool SysAudio { get; set; } = true;
    public string SysDevice { get; set; } = "";

#if MAC
    // Option+letter types characters on a Mac, so the shortcuts use Control+Option ("Ctrl+Alt" here, shown as ⌃⌥)
    public string HotkeyToggle { get; set; } = "Ctrl+Alt+X";
    public string HotkeyShot { get; set; } = "Ctrl+Alt+C";   // ⌃⌥S belongs to Tidy
    /// <summary>macOS has shown its own question about screen recording (it does so only once).</summary>
    public bool ScreenAsked { get; set; }
    /// <summary>"Start at login" was switched on once by itself, or the user has decided.</summary>
    public bool LoginDefaultDone { get; set; }
    /// <summary>The version that ran last, and whether it was allowed to record the screen: an update makes macOS forget that.</summary>
    public string LastVersion { get; set; } = "";
    public bool HadScreenAccess { get; set; }
    /// <summary>The version being installed; still set and still newer at the next start = it didn't work.</summary>
    public string Updating { get; set; } = "";
#else
    public string HotkeyToggle { get; set; } = "Alt+X";
    public string HotkeyShot { get; set; } = "Alt+A";
#endif
    /// <summary>1 = the start/stop default moved from Ctrl+Alt+R to Alt+X (kept untouched if the user picked another key).</summary>
    public int HotkeyDefaults { get; set; } = 1;
    public string HotkeyAudio { get; set; } = "Ctrl+Alt+A";
    public string HotkeyShow { get; set; } = "Ctrl+Alt+K";

    public bool ShowIndicator { get; set; } = true;
    public bool CountdownOn { get; set; } = true;   // 3-2-1 before recording
    public bool Notifications { get; set; } = true; // own notification after screenshots and recordings
    public bool CheckForUpdatesAutomatically { get; set; } = true;
    /// <summary>On an HDR display: record HDR10 (HEVC 10-bit) instead of tone-mapped SDR.</summary>
    public bool RecordHdr { get; set; } = false;
    public DateTime LastUpdateCheckUtc { get; set; } = DateTime.MinValue;
    public string SkippedVersion { get; set; } = "";
    public bool AlwaysOnTop { get; set; } = false;  // main window always on top
    /// <summary>
    /// Off (default): the one-off choices (screenshot mode, tool, colour; recording source and area) start from the standard
    /// ones every time. On: the last used ones are kept, also over a restart. The thickness is a preference: it is always kept.
    /// </summary>
    public bool RememberChoices { get; set; }

    // Last chosen area (physical pixels, virtual screen coordinates); none if W=0
    public int RegionX { get; set; }
    public int RegionY { get; set; }
    public int RegionW { get; set; }
    public int RegionH { get; set; }
    public string OutputDir { get; set; } = "";

    public string VideoFormat { get; set; } = "mp4";
    public string AudioFormat { get; set; } = "mp3";
    public string Quality { get; set; } = "copy";
    public string Resolution { get; set; } = "orig";

    public string DetectedEncoder { get; set; } = "";

    /// <summary>UI language: "en", "tr" or "" (by the Windows language).</summary>
    public string Language { get; set; } = "";

    // Screenshot editor: last tool / thickness / color
    public string AnnotTool { get; set; } = "rect";
    public int AnnotSize { get; set; } = 4;
    public int AnnotColor { get; set; } = 0;
    /// <summary>How a screenshot area is chosen: "area" (rectangle), "free" (freeform) or "full" (whole screen). Last used.</summary>
    public string ShotMode { get; set; } = "area";

    /// <summary>The screenshot editor starts with the standard way of selecting, tool (rectangle) and colour again. The thickness stays.</summary>
    public void ForgetShot() { ShotMode = "area"; AnnotTool = "rect"; AnnotColor = 0; }
    /// <summary>The next recording starts from "Screen" again. Which screen that is stays: it is a device, like the microphone.</summary>
    public void ForgetSource() { Source = "screen"; RegionX = RegionY = RegionW = RegionH = 0; }
    public void ForgetChoices() { ForgetShot(); ForgetSource(); }

    /// <summary>Headless tests must not write the real settings file.</summary>
    public static bool NoSave;

    /// <summary>True when no settings file existed yet (the very first start on this PC). Not saved.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool FirstRun { get; private set; }

    /// <summary>Recordings folder name of the old recorder (Kesit), still used if it exists.</summary>
    const string LegacyOutputFolder = "Kesit Kayıtları";

    /// <summary>Default recordings folder: the old one (legacy Turkish name) if it exists, otherwise the new name in the UI language.</summary>
    public static string DefaultOutputDir
    {
        get
        {
            var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            var old = Path.Combine(videos, LegacyOutputFolder);
            return Directory.Exists(old) ? old : Path.Combine(videos, Loc.T("file.outputFolder"));
        }
    }

    public static string DataDir => AppPaths.Data;
    static string FilePath => Path.Combine(DataDir, "settings.json");
    static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var s = JsonSerializer.Deserialize<Settings>(json) ?? new();
                // settings from before the Alt+X default: move the untouched old default over, once
                if (!json.Contains("\"HotkeyDefaults\""))
                {
                    if (s.HotkeyToggle == "Ctrl+Alt+R") s.HotkeyToggle = "Alt+X";
                    s.HotkeyDefaults = 1;
                    s.Save();
                }
                // what an older version (or the last run) left behind
                if (!s.RememberChoices) s.ForgetChoices();
                return s;
            }
        }
        catch { }
        return new Settings { FirstRun = !File.Exists(FilePath) };
    }

    /// <summary>If the recordings folder is empty (first start), set the default once the language is known.</summary>
    public void FillDefaults()
    {
        if (string.IsNullOrWhiteSpace(OutputDir)) OutputDir = DefaultOutputDir;
    }

    public void Save()
    {
        if (NoSave) return;
        try { Directory.CreateDirectory(DataDir); File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opt)); } catch { }
    }
}

#if !MAC
/// <summary>Parsing of shortcuts in the "Ctrl+Alt+R" format.</summary>
public static class Hotkey
{
    public static bool TryParse(string s, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        foreach (var raw in s.Split('+'))
        {
            var p = raw.Trim();
            switch (p.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= Native.MOD_CONTROL; break;
                case "alt": mods |= Native.MOD_ALT; break;
                case "shift": mods |= Native.MOD_SHIFT; break;
                case "win": mods |= Native.MOD_WIN; break;
                default:
                    var kc = new KeyConverter();
                    try
                    {
                        if (kc.ConvertFromInvariantString(p) is Key k && k != Key.None) vk = (uint)KeyInterop.VirtualKeyFromKey(k);
                    }
                    catch { return false; }
                    break;
            }
        }
        return vk != 0;
    }

    public static string Format(ModifierKeys m, Key k)
    {
        var parts = new List<string>();
        if (m.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (m.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (m.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (m.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(new KeyConverter().ConvertToInvariantString(k));
        return string.Join("+", parts);
    }
}
#endif
