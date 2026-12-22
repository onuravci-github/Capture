using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace Capture;

/// <summary>A connected display. Bounds are macOS' global points (origin: top left of the main display); Scale is pixels per point.</summary>
public sealed record MacDisplay(uint Id, int Index, bool Primary, Rect Bounds, double Scale)
{
    public int PixelW => (int)Math.Round(Bounds.Width * Scale);
    public int PixelH => (int)Math.Round(Bounds.Height * Scale);
    public override string ToString() => Loc.F(Primary ? "src.monitorPrimary" : "src.monitor", Index + 1) + $"  ·  {PixelW}×{PixelH}";
}

/// <summary>The few macOS system calls the C# side needs. On any other system (development preview) they answer with safe defaults.</summary>
public static unsafe class MacNative
{
    static readonly bool Mac = OperatingSystem.IsMacOS();

    // ---------- displays and mouse (Core Graphics) ----------

    const string CG = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [StructLayout(LayoutKind.Sequential)] struct CGPoint { public double X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct CGRect { public double X, Y, W, H; }
    [DllImport(CG)] static extern int CGGetActiveDisplayList(uint max, uint* ids, uint* count);
    [DllImport(CG)] static extern uint CGMainDisplayID();
    [DllImport(CG)] static extern CGRect CGDisplayBounds(uint id);
    [DllImport(CG)] static extern IntPtr CGDisplayCopyDisplayMode(uint id);
    [DllImport(CG)] static extern nuint CGDisplayModeGetWidth(IntPtr mode);
    [DllImport(CG)] static extern nuint CGDisplayModeGetPixelWidth(IntPtr mode);
    [DllImport(CG)] static extern void CGDisplayModeRelease(IntPtr mode);
    [DllImport(CG)] static extern IntPtr CGEventCreate(IntPtr source);
    [DllImport(CG)] static extern CGPoint CGEventGetLocation(IntPtr ev);
    [DllImport(CF)] static extern void CFRelease(IntPtr o);

#if LOCAL_TESTS
    internal static List<MacDisplay> TestDisplays;
    internal static Point? TestMouse;
#endif

    /// <summary>All displays, the main one first.</summary>
    public static List<MacDisplay> Displays()
    {
#if LOCAL_TESTS
        if (TestDisplays != null) return TestDisplays;
#endif
        var list = new List<MacDisplay>();
        if (Mac)
        {
            uint* ids = stackalloc uint[32]; uint n = 0;
            if (CGGetActiveDisplayList(32, ids, &n) == 0)
            {
                uint main = CGMainDisplayID();
                for (int i = 0; i < n; i++)
                {
                    var b = CGDisplayBounds(ids[i]);
                    double scale = 1;
                    var mode = CGDisplayCopyDisplayMode(ids[i]);
                    if (mode != IntPtr.Zero) { double w = CGDisplayModeGetWidth(mode); if (w > 0) scale = CGDisplayModeGetPixelWidth(mode) / w; CGDisplayModeRelease(mode); }
                    list.Add(new MacDisplay(ids[i], 0, ids[i] == main, new Rect(b.X, b.Y, b.W, b.H), scale));
                }
            }
        }
        if (list.Count == 0) list.Add(new MacDisplay(1, 0, true, new Rect(0, 0, 1512, 982), 2));
        return list.OrderByDescending(d => d.Primary).ThenBy(d => d.Bounds.X).Select((d, i) => d with { Index = i }).ToList();
    }

    public static Point Mouse()
    {
#if LOCAL_TESTS
        if (TestMouse is { } t) return t;
#endif
        if (!Mac) return new Point(400, 300);
        var ev = CGEventCreate(IntPtr.Zero);
        if (ev == IntPtr.Zero) return default;
        var p = CGEventGetLocation(ev); CFRelease(ev);
        return new Point(p.X, p.Y);
    }

    public static MacDisplay DisplayAt(Point p, List<MacDisplay> all = null) { all ??= Displays(); return all.FirstOrDefault(d => d.Bounds.Contains(p)) ?? all[0]; }
    public static MacDisplay DisplayUnderMouse(List<MacDisplay> all = null) => DisplayAt(Mouse(), all);

    // ---------- windows (Objective-C) ----------

    const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC)] static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr obj, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern void SendInt(IntPtr obj, IntPtr sel, nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern void SendBool(IntPtr obj, IntPtr sel, [MarshalAs(UnmanagedType.I1)] bool value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern void SendDouble(IntPtr obj, IntPtr sel, double value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern double GetDouble(IntPtr obj, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] static extern bool GetBool(IntPtr obj, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr SendStr(IntPtr obj, IntPtr sel, [MarshalAs(UnmanagedType.LPUTF8Str)] string arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr SendPtr(IntPtr obj, IntPtr sel, IntPtr arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr SendPtrPtr(IntPtr obj, IntPtr sel, IntPtr a, IntPtr b);
    static IntPtr Sel(string s) => sel_registerName(s);

    public const int LevelStatus = 25, LevelOverlay = 1000;   // NSStatusWindowLevel, NSScreenSaverWindowLevel (above the menu bar and the Dock)

    /// <summary>
    /// Puts a window above everything, on every Space and over full-screen apps. Its pictures are kept out of captures by the
    /// helper; sharingType does the same for other programs on older systems.
    /// </summary>
    public static void Show(Window w, int level, bool clickThrough = false, bool shadow = true)
    {
        // before it appears: otherwise opening over a full-screen app can jump to the desktop. Again after it: Avalonia sets some of it on its own
        Float(w, level, clickThrough, shadow);
        w.Opened += (_, _) => Float(w, level, clickThrough, shadow);
        w.Show();
        App.Me?.Session?.HideWindows();
    }

    /// <summary>See Show; for a window that is on the screen already.</summary>
    public static void Float(Window w, int level, bool clickThrough = false, bool shadow = true)
    {
        if (!Mac || w.TryGetPlatformHandle() is not IMacOSTopLevelPlatformHandle h || h.NSWindow == IntPtr.Zero) return;
        var win = h.NSWindow;
        SendInt(win, Sel("setLevel:"), level);
        SendInt(win, Sel("setCollectionBehavior:"), 1 | 16 | 64 | 256);   // canJoinAllSpaces, stationary, ignoresCycle, fullScreenAuxiliary
        SendInt(win, Sel("setSharingType:"), 0);                          // NSWindowSharingNone
        SendBool(win, Sel("setIgnoresMouseEvents:"), clickThrough);
        SendBool(win, Sel("setHasShadow:"), shadow);
    }

    /// <summary>The macOS version, for the log and the feedback draft.</summary>
    public static string SystemVersion => Mac ? Environment.OSVersion.Version.ToString() : "preview";

    // ---------- clipboard ----------

    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr SendBytes(IntPtr obj, IntPtr sel, byte* bytes, nuint length);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] static extern bool SetData(IntPtr obj, IntPtr sel, IntPtr data, IntPtr type);

    /// <summary>Puts a PNG picture on the clipboard at once.</summary>
    public static bool Put(byte[] png)
    {
        var board = Send(objc_getClass("NSPasteboard"), Sel("generalPasteboard"));
        Send(board, Sel("clearContents"));
        fixed (byte* p = png) return SetData(board, Sel("setData:forType:"), SendBytes(objc_getClass("NSData"), Sel("dataWithBytes:length:"), p, (nuint)png.Length), SendStr(objc_getClass("NSString"), Sel("stringWithUTF8String:"), "public.png"));
    }

    // ---------- sound output (AVAudioPlayer) ----------

    /// <summary>Plays one sound file. Everything is a no-op when there is no player (other systems, an unreadable file).</summary>
    public sealed class SoundPlayer : IDisposable
    {
        IntPtr player;

        public SoundPlayer(string file)
        {
            if (!Mac) return;
            try
            {
                NativeLibrary.Load("/System/Library/Frameworks/AVFoundation.framework/AVFoundation");
                var path = SendStr(objc_getClass("NSString"), Sel("stringWithUTF8String:"), file);
                var url = SendPtr(objc_getClass("NSURL"), Sel("fileURLWithPath:"), path);
                player = SendPtrPtr(Send(objc_getClass("AVAudioPlayer"), Sel("alloc")), Sel("initWithContentsOfURL:error:"), url, IntPtr.Zero);
                if (player != IntPtr.Zero) GetBool(player, Sel("prepareToPlay"));
            }
            catch (Exception e) { Log.Write("Sound: " + e.Message); player = IntPtr.Zero; }
        }

        // the decoder thread reads the position while the window may be closing: one at a time
        readonly object gate = new();
        public bool Ready { get { lock (gate) return player != IntPtr.Zero; } }
        public double Position { get { lock (gate) return player != IntPtr.Zero ? GetDouble(player, Sel("currentTime")) : 0; } set { lock (gate) if (player != IntPtr.Zero) SendDouble(player, Sel("setCurrentTime:"), value); } }
        public bool Playing { get { lock (gate) return player != IntPtr.Zero && GetBool(player, Sel("isPlaying")); } }
        public void Play() { lock (gate) if (player != IntPtr.Zero) GetBool(player, Sel("play")); }
        public void Pause() { lock (gate) if (player != IntPtr.Zero) Send(player, Sel("pause")); }
        public void Dispose() { lock (gate) { if (player == IntPtr.Zero) return; Send(player, Sel("stop")); Send(player, Sel("release")); player = IntPtr.Zero; } }
    }
}
