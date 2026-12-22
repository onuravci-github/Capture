using System.Runtime.InteropServices;
using Avalonia.Input;
using Avalonia.Threading;

namespace Capture;

/// <summary>
/// Shortcuts that work in every app (Carbon hot keys: no special permission needed). In the settings file they look like on
/// Windows, "Ctrl+Alt+X"; on screen like on a Mac, "⌃⌥X". A letter means the key that types it on the current keyboard layout.
/// </summary>
public static unsafe class Hotkey
{
    const uint Command = 0x100, Shift = 0x200, Option = 0x800, Control = 0x1000;
    const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";

    [StructLayout(LayoutKind.Sequential)] struct EventType { public uint Class, Kind; }
    [StructLayout(LayoutKind.Sequential)] struct KeyId { public uint Signature, Id; }
    [DllImport(Carbon)] static extern IntPtr GetApplicationEventTarget();
    [DllImport(Carbon)] static extern int InstallEventHandler(IntPtr target, delegate* unmanaged<IntPtr, IntPtr, IntPtr, int> handler, nuint count, EventType* types, IntPtr data, IntPtr* handlerRef);
    [DllImport(Carbon)] static extern int GetEventParameter(IntPtr ev, uint name, uint type, IntPtr actualType, nuint size, IntPtr actualSize, void* data);
    [DllImport(Carbon)] static extern int RegisterEventHotKey(uint code, uint mods, KeyId id, IntPtr target, uint options, IntPtr* hotKey);
    [DllImport(Carbon)] static extern int UnregisterEventHotKey(IntPtr hotKey);

    static readonly List<IntPtr> keys = new();
    static bool installed;
    /// <summary>The number given to Register. On the UI thread.</summary>
    public static event Action<int> Pressed;

    [UnmanagedCallersOnly]
    static int OnKey(IntPtr next, IntPtr ev, IntPtr data)
    {
        KeyId id = default;
        if (GetEventParameter(ev, 0x2D2D2D2D /* '----' */, 0x686B6964 /* 'hkid' */, IntPtr.Zero, (nuint)sizeof(KeyId), IntPtr.Zero, &id) != 0) return 0;
        int n = (int)id.Id;
        Dispatcher.UIThread.Post(() => Pressed?.Invoke(n));
        return 0;
    }

    /// <summary>False if the text is no shortcut or another app holds the keys. Always true in the development preview.</summary>
    public static bool Register(int number, string text)
    {
        if (!TryParse(text, out uint code, out uint mods)) return false;
        if (!OperatingSystem.IsMacOS()) return true;
        if (MacSystem.UsedByMac(mods, code)) return false;
        try
        {
            if (!installed)
            {
                var t = new EventType { Class = 0x6B657962 /* 'keyb' */, Kind = 5 /* pressed */ };
                if (InstallEventHandler(GetApplicationEventTarget(), &OnKey, 1, &t, IntPtr.Zero, null) != 0) return false;
                installed = true;
            }
            IntPtr k;
            if (RegisterEventHotKey(code, mods, new KeyId { Signature = 0x43617074 /* 'Capt' */, Id = (uint)number }, GetApplicationEventTarget(), 0, &k) != 0) return false;
            keys.Add(k);
            return true;
        }
        catch (Exception e) { Log.Write("Shortcut: " + e.Message); return false; }
    }

    public static void Clear() { foreach (var k in keys) UnregisterEventHotKey(k); keys.Clear(); }

    // ---------- text ----------

    /// <summary>Key position → macOS key code, named by the US keyboard.</summary>
    static readonly Dictionary<string, uint> Codes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = 0, ["S"] = 1, ["D"] = 2, ["F"] = 3, ["H"] = 4, ["G"] = 5, ["Z"] = 6, ["X"] = 7, ["C"] = 8, ["V"] = 9, ["B"] = 11, ["Q"] = 12, ["W"] = 13, ["E"] = 14, ["R"] = 15, ["Y"] = 16, ["T"] = 17,
        ["1"] = 18, ["2"] = 19, ["3"] = 20, ["4"] = 21, ["6"] = 22, ["5"] = 23, ["9"] = 25, ["7"] = 26, ["8"] = 28, ["0"] = 29, ["O"] = 31, ["U"] = 32, ["I"] = 34, ["P"] = 35, ["L"] = 37, ["J"] = 38, ["K"] = 40, ["N"] = 45, ["M"] = 46,
        ["Equal"] = 24, ["Minus"] = 27, ["BracketRight"] = 30, ["BracketLeft"] = 33, ["Quote"] = 39, ["Semicolon"] = 41, ["Backslash"] = 42, ["Comma"] = 43, ["Slash"] = 44, ["Period"] = 47, ["Backquote"] = 50, ["IntlBackslash"] = 10,
        ["Space"] = 49, ["Enter"] = 36, ["Tab"] = 48, ["ArrowLeft"] = 123, ["ArrowRight"] = 124, ["ArrowDown"] = 125, ["ArrowUp"] = 126, ["Home"] = 115, ["End"] = 119, ["PageUp"] = 116, ["PageDown"] = 121,
        ["F1"] = 122, ["F2"] = 120, ["F3"] = 99, ["F4"] = 118, ["F5"] = 96, ["F6"] = 97, ["F7"] = 98, ["F8"] = 100, ["F9"] = 101, ["F10"] = 109, ["F11"] = 103, ["F12"] = 111,
        ["F13"] = 105, ["F14"] = 107, ["F15"] = 113, ["F16"] = 106, ["F17"] = 64, ["F18"] = 79, ["F19"] = 80, ["F20"] = 90,
    };

    static readonly Dictionary<string, string> Signs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Equal"] = "=", ["Minus"] = "-", ["BracketRight"] = "]", ["BracketLeft"] = "[", ["Quote"] = "'", ["Semicolon"] = ";", ["Backslash"] = "\\", ["Comma"] = ",", ["Slash"] = "/", ["Period"] = ".", ["Backquote"] = "`", ["IntlBackslash"] = "§",
        ["Enter"] = "↩", ["Tab"] = "⇥", ["ArrowLeft"] = "←", ["ArrowRight"] = "→", ["ArrowDown"] = "↓", ["ArrowUp"] = "↑", ["Home"] = "↖", ["End"] = "↘", ["PageUp"] = "⇞", ["PageDown"] = "⇟",
    };

    public static bool TryParse(string s, out uint code, out uint mods)
    {
        code = 0; mods = 0; bool key = false;
        foreach (var raw in (s ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = raw.Trim();
            switch (p.ToLowerInvariant())
            {
                case "ctrl": mods |= Control; break;
                case "alt": mods |= Option; break;
                case "shift": mods |= Shift; break;
                case "cmd": mods |= Command; break;
                default:
                    if (!Codes.TryGetValue(p, out code)) return false;
                    if (p.Length == 1 && char.IsAsciiLetter(p[0])) code = MacSystem.KeyCode(char.ToLowerInvariant(p[0]), code);
                    key = true; break;
            }
        }
        return key;
    }

    /// <summary>"Ctrl+Alt+X" → "⌃⌥X" ("" stays empty).</summary>
    public static string Show(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        string mods = "", key = "";
        foreach (var raw in s.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = raw.Trim();
            switch (p.ToLowerInvariant())
            {
                case "ctrl": mods += "⌃"; break;
                case "alt": mods += "⌥"; break;
                case "shift": mods += "⇧"; break;
                case "cmd": mods += "⌘"; break;
                default: key = Signs.TryGetValue(p, out var sign) ? sign : p; break;
            }
        }
        return mods + key;
    }

    /// <summary>For a menu's shortcut column; null for keys it has no sign for.</summary>
    public static KeyGesture Gesture(string s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var m = KeyModifiers.None; Key? key = null;
        foreach (var raw in s.Split('+', StringSplitOptions.RemoveEmptyEntries))
            switch (raw.Trim().ToLowerInvariant())
            {
                case "ctrl": m |= KeyModifiers.Control; break;
                case "alt": m |= KeyModifiers.Alt; break;
                case "shift": m |= KeyModifiers.Shift; break;
                case "cmd": m |= KeyModifiers.Meta; break;
                case var p when p.Length == 1 && char.IsAsciiLetter(p[0]): key = Key.A + (p[0] - 'a'); break;
                default: return null;
            }
        return key is { } k ? new KeyGesture(k, m) : null;
    }

    /// <summary>The pressed keys as settings text; null if this key can't be used (a modifier alone, an unknown key).</summary>
    public static string From(KeyModifiers m, Key key, PhysicalKey at)
    {
        var pos = at.ToString();
        if (pos.StartsWith("Digit")) pos = pos[5..];
        if (!Codes.ContainsKey(pos)) return null;
        // the letter the user's keyboard shows there (Turkish F, AZERTY…)
        var name = key is >= Key.A and <= Key.Z ? key.ToString() : pos;
        var parts = new List<string>();
        if (m.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (m.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (m.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (m.HasFlag(KeyModifiers.Meta)) parts.Add("Cmd");
        parts.Add(name);
        return string.Join("+", parts);
    }

    public static bool IsFunctionKey(PhysicalKey k) => k is >= PhysicalKey.F1 and <= PhysicalKey.F20;
}
