using System.IO;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace Capture;

/// <summary>System calls around the app itself: helper programs, the app in front, naps, the keyboard layout. No-ops on other systems.</summary>
public static unsafe class MacSystem
{
    static readonly bool Mac = OperatingSystem.IsMacOS();
    const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon", CoreServices = "/System/Library/Frameworks/CoreServices.framework/CoreServices",
        CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", ObjC = "/usr/lib/libobjc.A.dylib";

    [DllImport("libc")] static extern uint getuid();
    [DllImport("libc")] static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
    [DllImport("libc")] static extern IntPtr* _NSGetEnviron();
    // posix_spawnattr_t is one pointer on macOS (spawn.h); these return the error number instead of setting errno
    [DllImport("libc")] static extern int posix_spawnattr_init(IntPtr* attr);
    [DllImport("libc")] static extern int posix_spawnattr_setflags(IntPtr* attr, short flags);
    [DllImport("libc")] static extern int posix_spawnattr_destroy(IntPtr* attr);
    [DllImport("libc")] static extern int posix_spawn(int* pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr fileActions, IntPtr* attr, IntPtr* argv, IntPtr envp);

    [DllImport(ObjC)] static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] static extern IntPtr objc_autoreleasePoolPush();
    [DllImport(ObjC)] static extern void objc_autoreleasePoolPop(IntPtr pool);
    [DllImport(ObjC)] static extern IntPtr objc_retain(IntPtr obj);
    [DllImport(ObjC)] static extern void objc_release(IntPtr obj);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Get(IntPtr obj, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern int GetInt(IntPtr obj, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern long GetLong(IntPtr obj, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Get(IntPtr obj, IntPtr sel, IntPtr arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr GetStr(IntPtr obj, IntPtr sel, [MarshalAs(UnmanagedType.LPUTF8Str)] string arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr GetWith(IntPtr obj, IntPtr sel, ulong options, IntPtr reason);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern byte Is(IntPtr obj, IntPtr sel, IntPtr arg);

    [DllImport(Carbon)] static extern IntPtr TISCopyCurrentKeyboardLayoutInputSource();
    [DllImport(Carbon)] static extern IntPtr TISCopyCurrentASCIICapableKeyboardLayoutInputSource();
    [DllImport(Carbon)] static extern IntPtr TISGetInputSourceProperty(IntPtr source, IntPtr key);
    [DllImport(Carbon)] static extern byte LMGetKbdType();
    [DllImport(Carbon)] static extern int CopySymbolicHotKeys(IntPtr* list);
    [DllImport(CoreServices)] static extern int UCKeyTranslate(IntPtr layout, ushort code, ushort action, uint modifiers, uint keyboard, uint options, uint* deadKeys, nuint max, nuint* length, char* text);
    [DllImport(CoreFoundation)] static extern IntPtr CFDataGetBytePtr(IntPtr data);
    [DllImport(CoreFoundation)] static extern void CFRelease(IntPtr obj);
    [DllImport(CoreFoundation)] static extern IntPtr CFNotificationCenterGetDistributedCenter();
    [DllImport(CoreFoundation)] static extern void CFNotificationCenterAddObserver(IntPtr center, IntPtr observer, delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void> callback, IntPtr name, IntPtr obj, nint suspension);

    static IntPtr Sel(string s) => sel_registerName(s);
    static IntPtr Text(string s) => GetStr(objc_getClass("NSString"), Sel("stringWithUTF8String:"), s);
    /// <summary>The value of an exported CFStringRef constant.</summary>
    static IntPtr Constant(string library, string name) => *(IntPtr*)NativeLibrary.GetExport(NativeLibrary.Load(library), name);

    /// <summary>Runs with an autorelease pool; a problem is only logged.</summary>
    static T Safely<T>(T fallback, Func<T> act)
    {
        if (!Mac) return fallback;
        var pool = objc_autoreleasePoolPush();
        try { return act(); } catch (Exception e) { Log.Write("macOS call: " + e.Message); return fallback; } finally { objc_autoreleasePoolPop(pool); }
    }

    // ---------- programs ----------

    public static uint UserId => Mac ? getuid() : 0;
    public static bool CanWrite(string path) => Mac && access(path, 2 /* W_OK */) == 0;

    /// <summary>
    /// Starts a program in a session of its own, so that nothing ends it together with Capture (Process.Start can't leave Capture's
    /// process group, and launchd ends what is left in there).
    /// </summary>
    public static void SpawnDetached(string exe, params string[] args)
    {
        if (!Mac) throw new PlatformNotSupportedException();
        const short SetSid = 0x0400;   // POSIX_SPAWN_SETSID
        var texts = args.Prepend(exe).Select(Marshal.StringToCoTaskMemUTF8).ToArray();
        try
        {
            var argv = stackalloc IntPtr[texts.Length + 1];
            for (int i = 0; i < texts.Length; i++) argv[i] = texts[i];
            argv[texts.Length] = IntPtr.Zero;
            IntPtr attr; int pid, error = posix_spawnattr_init(&attr);
            if (error == 0)
            {
                error = posix_spawnattr_setflags(&attr, SetSid);
                if (error == 0) error = posix_spawn(&pid, exe, IntPtr.Zero, &attr, argv, *_NSGetEnviron());
                posix_spawnattr_destroy(&attr);
            }
            if (error != 0) throw new IOException($"{exe} could not be started (error {error})");
        }
        finally { foreach (var t in texts) Marshal.FreeCoTaskMem(t); }
    }

    // ---------- the app in front ----------

    /// <summary>
    /// The app in front, to give it the keyboard back after an overlay of ours: closing the last window of a menu bar app leaves no
    /// app active. The returned action works once and does nothing if Capture itself was in front.
    /// </summary>
    public static Action RememberFront()
    {
        var app = Safely(IntPtr.Zero, () =>
        {
            var a = Get(Get(objc_getClass("NSWorkspace"), Sel("sharedWorkspace")), Sel("frontmostApplication"));
            return a == IntPtr.Zero || GetInt(a, Sel("processIdentifier")) == Environment.ProcessId ? IntPtr.Zero : objc_retain(a);
        });
        return () =>
        {
            if (app == IntPtr.Zero) return;
            var a = app; app = IntPtr.Zero;
            Safely(0, () =>
            {
                // since macOS 14 the app in front has to agree before another one may come forward
                var self = Get(objc_getClass("NSApplication"), Sel("sharedApplication")); var yield = Sel("yieldActivationToApplication:");
                if (Is(self, Sel("respondsToSelector:"), yield) != 0) Get(self, yield, a);
                Is(a, Sel("activateWithOptions:"), 0);
                objc_release(a);
                return 0;
            });
        };
    }

    /// <summary>Gives the focus back after a start at login (Avalonia takes it at every start).</summary>
    public static void StepBack() => Safely(0, () => { Get(Get(objc_getClass("NSApplication"), Sel("sharedApplication")), Sel("deactivate")); return 0; });

    static IntPtr awake;
    /// <summary>App Nap would slow down the shortcuts and timers of an app without a visible window. The Mac may still go to sleep.</summary>
    public static void NoNap() => Safely(0, () =>
    {
        if (awake == IntPtr.Zero) awake = objc_retain(GetWith(Get(objc_getClass("NSProcessInfo"), Sel("processInfo")), Sel("beginActivityWithOptions:reason:"), 0x00EFFFFF /* user initiated, sleep allowed */, Text("Shortcuts and recording")));
        return 0;
    });

    // ---------- keyboard (main thread only, says TextInputSources.h) ----------

    /// <summary>
    /// The key that types this letter. Shortcuts are registered by key position, and X sits elsewhere on Turkish F or Dvorak.
    /// With a layout that has no such letter (Russian…) the user's last Latin layout decides.
    /// </summary>
    public static uint KeyCode(char letter, uint usual) => Safely(usual, () =>
    {
        var key = Constant(Carbon, "kTISPropertyUnicodeKeyLayoutData"); uint keyboard = LMGetKbdType();
        var text = stackalloc char[4];
        for (int pass = 0; pass < 2; pass++)
        {
            var source = pass == 0 ? TISCopyCurrentKeyboardLayoutInputSource() : TISCopyCurrentASCIICapableKeyboardLayoutInputSource();
            if (source == IntPtr.Zero) continue;
            try
            {
                var data = TISGetInputSourceProperty(source, key);   // owned by the source; missing for a few old layouts
                if (data == IntPtr.Zero) continue;
                var layout = CFDataGetBytePtr(data);
                for (ushort code = 0; code < 128; code++)
                {
                    uint dead = 0; nuint length = 0;
                    if (UCKeyTranslate(layout, code, 0 /* key down */, 0, keyboard, 1 /* no dead keys */, &dead, 4, &length, text) == 0 && length == 1 && text[0] == letter) return code;
                }
            }
            finally { CFRelease(source); }
        }
        return usual;
    });

    static Action layoutChanged;
    [UnmanagedCallersOnly] static void OnLayout(IntPtr center, IntPtr observer, IntPtr name, IntPtr obj, IntPtr info) => Dispatcher.UIThread.Post(() => layoutChanged?.Invoke());

    /// <summary>Calls back whenever the user switches to another keyboard layout.</summary>
    public static void WatchKeyboardLayout(Action changed) => Safely(0, () =>
    {
        bool first = layoutChanged == null; layoutChanged = changed;
        if (first) CFNotificationCenterAddObserver(CFNotificationCenterGetDistributedCenter(), IntPtr.Zero, &OnLayout, Constant(Carbon, "kTISNotifySelectedKeyboardInputSourceChanged"), IntPtr.Zero, 4 /* deliver immediately */);
        return 0;
    });

    /// <summary>One of macOS' own shortcuts (⌘Space, ⇧⌘4…): registering it "works", but it would never arrive.</summary>
    public static bool UsedByMac(uint mods, uint code) => Safely(false, () =>
    {
        IntPtr list = IntPtr.Zero;
        if (CopySymbolicHotKeys(&list) != 0 || list == IntPtr.Zero) return false;
        try
        {
            long n = GetLong(list, Sel("count"));
            for (long i = 0; i < n; i++)
            {
                var k = Get(list, Sel("objectAtIndex:"), (IntPtr)i);
                long Value(string key) => Get(k, Sel("objectForKey:"), Text(key)) is var v && v != IntPtr.Zero ? GetLong(v, Sel("longLongValue")) : -1;
                if (Value("kHISymbolicHotKeyEnabled") == 1 && Value("kHISymbolicHotKeyCode") == code && (Value("kHISymbolicHotKeyModifiers") & 0x1B00) == mods) return true;
            }
            return false;
        }
        finally { CFRelease(list); }
    });
}
