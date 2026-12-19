using System.IO;
using System.Text.Json;
using System.Windows.Input;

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

    public string HotkeyToggle { get; set; } = "Ctrl+Alt+R";
    public string HotkeyAudio { get; set; } = "Ctrl+Alt+A";
    public string HotkeyShow { get; set; } = "Ctrl+Alt+K";
    public string HotkeyShot { get; set; } = "Alt+A";

    public bool ShowIndicator { get; set; } = true;
    public bool CountdownOn { get; set; } = true;   // 3-2-1 before recording
    public bool Notifications { get; set; } = true; // own notification after screenshots and recordings
    public bool CheckForUpdatesAutomatically { get; set; } = true;
    /// <summary>On an HDR display: record HDR10 (HEVC 10-bit) instead of tone-mapped SDR.</summary>
    public bool RecordHdr { get; set; } = false;
    public DateTime LastUpdateCheckUtc { get; set; } = DateTime.MinValue;
    public string SkippedVersion { get; set; } = "";
    public bool AlwaysOnTop { get; set; } = false;  // main window always on top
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
    public string AnnotTool { get; set; } = "arrow";
    public int AnnotSize { get; set; } = 4;
    public int AnnotColor { get; set; } = 0;

    /// <summary>Headless tests must not write the real settings file.</summary>
    public static bool NoSave;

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
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { }
        return new Settings();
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
