using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Capture;

/// <summary>
/// Fallback when RegisterHotKey fails because another app holds the key: a low-level keyboard hook.
/// Catches the matching key combination and does not pass it on to other apps.
/// </summary>
sealed class KeyHook : IDisposable
{
    delegate IntPtr Proc(int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, Proc fn, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    [StructLayout(LayoutKind.Sequential)] struct KBD { public uint vk, scan, flags, time; public IntPtr extra; }

    readonly Proc proc;
    IntPtr hook;
    readonly List<(uint mods, uint vk, int id)> keys = new();
    public event Action<int> Pressed;

    public KeyHook() { proc = Callback; }

    /// <summary>While a shortcut box is active: catches and swallows the first combination (including ones other apps use).</summary>
    Action<uint, uint> capture;
    public void BeginCapture(Action<uint, uint> cb) { capture = cb; Install(); }
    public void EndCapture() { capture = null; if (keys.Count == 0) Unhook(); }

    void Install()
    {
        if (hook != IntPtr.Zero) return;
        using var cur = Process.GetCurrentProcess();
        hook = SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, proc, GetModuleHandle(cur.MainModule?.ModuleName), 0);
        if (hook == IntPtr.Zero) Log.Write("Could not install the keyboard hook: " + Marshal.GetLastWin32Error());
    }

    public void Set(IEnumerable<(uint mods, uint vk, int id)> list)
    {
        keys.Clear(); keys.AddRange(list);
        if (keys.Count > 0) Install();
        else if (capture == null) Unhook();
    }

    static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    IntPtr Callback(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0 && (w == (IntPtr)0x100 || w == (IntPtr)0x104)) // WM_KEYDOWN / WM_SYSKEYDOWN
        {
            var k = Marshal.PtrToStructure<KBD>(l);
            if (k.vk != 0xE8) // ignore the key we send ourselves to block menus
            {
                uint mods = 0;
                if (Down(0x11)) mods |= Native.MOD_CONTROL;
                if (Down(0x12)) mods |= Native.MOD_ALT;
                if (Down(0x10)) mods |= Native.MOD_SHIFT;
                if (Down(0x5B) || Down(0x5C)) mods |= Native.MOD_WIN;
                if (capture != null)
                {
                    bool modKey = k.vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C;
                    if (modKey) return CallNextHookEx(hook, code, w, l);
                    if ((mods & Native.MOD_ALT) != 0) { keybd_event(0xE8, 0, 0, UIntPtr.Zero); keybd_event(0xE8, 0, 2, UIntPtr.Zero); }
                    var cb = capture; uint m2 = mods, v2 = k.vk;
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => cb(m2, v2));
                    return (IntPtr)1;
                }
                foreach (var (m, vk, id) in keys)
                {
                    if (vk == k.vk && m == mods)
                    {
                        // Send a harmless key so releasing Alt does not open the app menu
                        if ((mods & Native.MOD_ALT) != 0) { keybd_event(0xE8, 0, 0, UIntPtr.Zero); keybd_event(0xE8, 0, 2, UIntPtr.Zero); }
                        var id2 = id;
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Pressed?.Invoke(id2));
                        return (IntPtr)1;
                    }
                }
            }
        }
        return CallNextHookEx(hook, code, w, l);
    }

    void Unhook() { if (hook != IntPtr.Zero) { UnhookWindowsHookEx(hook); hook = IntPtr.Zero; } }
    public void Dispose() => Unhook();
}
