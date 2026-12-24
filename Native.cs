using System.Runtime.InteropServices;
using System.Text;

namespace Capture;

/// <summary>Win32 / DXGI helpers (without loading WinForms, to stay light).</summary>
public static class Native
{
    // ---------- General ----------
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    [DllImport("user32.dll")] public static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint affinity);

    [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] static extern int CombineRgn(IntPtr dst, IntPtr a, IntPtr b, int mode);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);

    /// <summary>Gives a non-layered window rounded corners (layered windows cannot be excluded from capture).</summary>
    public static void RoundWindow(IntPtr h, int radiusPx)
    {
        GetWindowRect(h, out var r);
        SetWindowRgn(h, CreateRoundRectRgn(0, 0, r.W + 1, r.H + 1, radiusPx * 2, radiusPx * 2), true);
    }

    /// <summary>Hollow frame shape: only the border belongs to the window; clicks and image pass through the inside.</summary>
    public static void FrameWindow(IntPtr h, int thickPx)
    {
        GetWindowRect(h, out var r);
        var outer = CreateRectRgn(0, 0, r.W, r.H);
        var inner = CreateRectRgn(thickPx, thickPx, r.W - thickPx, r.H - thickPx);
        CombineRgn(outer, outer, inner, 4 /*RGN_DIFF*/);
        DeleteObject(inner);
        SetWindowRgn(h, outer, true);
    }

    /// <summary>Window that never activates and is not shown on the taskbar (non-layered).</summary>
    public static void MakeNoActivate(System.Windows.Window w)
    {
        var h = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
        long ex = (long)GetWindowLongPtr(h, -20);
        ex |= 0x80 /*TOOLWINDOW*/ | 0x08000000 /*NOACTIVATE*/ | 0x20 /*TRANSPARENT*/;
        SetWindowLongPtr(h, -20, (IntPtr)ex);
    }

    /// <summary>Excludes a window from screen capture; logs the result.</summary>
    public static bool Exclude(IntPtr h, string name)
    {
        bool ok = SetWindowDisplayAffinity(h, WDA_EXCLUDEFROMCAPTURE);
        int err = ok ? 0 : Marshal.GetLastWin32Error();
        GetWindowDisplayAffinity(h, out uint now);
        long ex = (long)GetWindowLongPtr(h, -20);
        Log.Write($"Excluded from capture ({name}): ok={ok} error={err} now=0x{now:X} exstyle=0x{ex:X}");
        return ok && now == WDA_EXCLUDEFROMCAPTURE;
    }
    /// <summary>Removes the exclusion (visible again in screen sharing such as Bridge).</summary>
    public static void Include(IntPtr h) => SetWindowDisplayAffinity(h, 0);
    [DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int n);

    /// <summary>
    /// Windows shell popups such as Start, search and the notification center stay above everything; our editor
    /// would stay behind them. Closes them after the image is taken (with Esc, the way Windows does it).
    /// </summary>
    public static bool DismissShellPopups()
    {
        bool any = false;
        var fg = GetForegroundWindow();
        var sb = new System.Text.StringBuilder(128);
        if (fg != IntPtr.Zero && GetClassName(fg, sb, 128) > 0 && sb.ToString() == "Windows.UI.Core.CoreWindow")
        {
            keybd_event(0x1B, 0, 0, UIntPtr.Zero); keybd_event(0x1B, 0, 2, UIntPtr.Zero);
            any = true;
        }
        var ov = FindWindow("NotifyIconOverflowWindow", null);
        if (ov != IntPtr.Zero && IsWindowVisible(ov)) { ShowWindow(ov, 0); any = true; }
        return any;
    }

    /// <summary>Closes the hidden tray icons box if open (it stays on top and covers our windows).</summary>
    public static void CloseTrayOverflow()
    {
        var ov = FindWindow("NotifyIconOverflowWindow", null);
        if (ov != IntPtr.Zero && IsWindowVisible(ov)) ShowWindow(ov, 0);
    }
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr p, IntPtr min, IntPtr max);

    public const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    public const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;
    public const int WM_HOTKEY = 0x0312;

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; public int W => Right - Left; public int H => Bottom - Top; }

    /// <summary>Trims the working set: keeps RAM low while waiting in the tray.</summary>
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr h, int idx, IntPtr v);

    /// <summary>Really brings a window to the front (without hitting Windows' focus-stealing restriction).</summary>
    public static void ForceForeground(IntPtr h)
    {
        if (h == IntPtr.Zero) return;
        if (IsIconic(h)) ShowWindow(h, 9);
        var fg = GetForegroundWindow();
        if (fg == h) return;
        uint me = GetCurrentThreadId();
        uint other = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, IntPtr.Zero);
        bool attached = other != 0 && other != me && AttachThreadInput(other, me, true);
        try
        {
            BringWindowToTop(h);
            SetForegroundWindow(h);
        }
        finally { if (attached) AttachThreadInput(other, me, false); }
        if (GetForegroundWindow() != h)
        {
            // Windows focus lock: send a harmless key event and try again
            keybd_event(0xE8, 0, 0, UIntPtr.Zero); keybd_event(0xE8, 0, 2, UIntPtr.Zero);
            SetForegroundWindow(h);
        }
    }

    public static void ForceForeground(System.Windows.Window w)
    {
        var h = new System.Windows.Interop.WindowInteropHelper(w).Handle;
        ForceForeground(h);
        w.Activate();
    }

    /// <summary>The virtual screen covering all screens (physical pixels).</summary>
    public static RECT VirtualScreen()
    {
#if LOCAL_TESTS
        if (TestMonitors is { } tm) return new RECT { Left = tm.Min(m => m.Bounds.Left), Top = tm.Min(m => m.Bounds.Top), Right = tm.Max(m => m.Bounds.Right), Bottom = tm.Max(m => m.Bounds.Bottom) };
#endif
        int x = GetSystemMetrics(76), y = GetSystemMetrics(77), w = GetSystemMetrics(78), h = GetSystemMetrics(79);
        return new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    /// <summary>Places a WPF window on a physical pixel rectangle.</summary>
    public static void PlaceWindow(System.Windows.Window w, RECT r, bool noActivate = false)
    {
        var h = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
        SetWindowPos(h, IntPtr.Zero, r.Left, r.Top, r.W, r.H, 0x0004 | (noActivate ? 0x0010u : 0u)); // NOZORDER
    }

    /// <summary>Moves a window to a physical pixel position without resizing it.</summary>
    public static void MoveWindowTo(System.Windows.Window w, int x, int y)
    {
        var h = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
        SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010); // NOSIZE | NOZORDER | NOACTIVATE
    }

    /// <summary>Window that passes mouse clicks to the windows below and stays out of capture.</summary>
    public static void MakeClickThrough(System.Windows.Window w)
    {
        var h = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
        long ex = (long)GetWindowLongPtr(h, -20);
        ex |= 0x20 /*TRANSPARENT*/ | 0x80000 /*LAYERED*/ | 0x80 /*TOOLWINDOW*/ | 0x08000000 /*NOACTIVATE*/;
        SetWindowLongPtr(h, -20, (IntPtr)ex);
    }

    public static void ExcludeFromCapture(System.Windows.Window w)
    {
        var h = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
        Exclude(h, w.GetType().Name);
    }

    public static MonitorInfo MonitorAt(int x, int y)
    {
        var mons = ListMonitors();
        return mons.FirstOrDefault(m => x >= m.Bounds.Left && x < m.Bounds.Right && y >= m.Bounds.Top && y < m.Bounds.Bottom)
               ?? mons.FirstOrDefault(m => m.Primary) ?? mons[0];
    }

    public static MonitorInfo MonitorUnderCursor() { GetCursorPos(out var p); return MonitorAt(p.X, p.Y); }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
    [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bi, uint usage);

    /// <summary>
    /// Captures the whole virtual screen right now, in process (~30 ms): hides no window, does not change focus.
    /// Windows excluded from capture (Capture's own windows) are not in the image.
    /// </summary>
    public static System.Windows.Media.Imaging.BitmapSource CaptureVirtualScreen()
    {
        var v = VirtualScreen();
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), bmp = CreateCompatibleBitmap(screen, v.W, v.H);
        var old = SelectObject(mem, bmp);
        try
        {
            BitBlt(mem, 0, 0, v.W, v.H, screen, v.Left, v.Top, 0x00CC0020 /*SRCCOPY*/ | 0x40000000 /*CAPTUREBLT*/);
            SelectObject(mem, old);
            // Read the pixels directly (GDI returns alpha 0; read as Bgr32 and ignore alpha)
            var bi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = v.W, biHeight = -v.H, biPlanes = 1, biBitCount = 32 };
            int stride = v.W * 4;
            var px = new byte[stride * v.H];
            GetDIBits(screen, bmp, 0, (uint)v.H, px, ref bi, 0);
            var bs = System.Windows.Media.Imaging.BitmapSource.Create(v.W, v.H, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, px, stride);
            bs.Freeze();
            return bs;
        }
        finally { DeleteObject(bmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen); }
    }

    public static void TrimMemory()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
        }
        catch { }
    }

    // ---------- Tray icon ----------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NOTIFYICONDATA
    {
        public int cbSize; public IntPtr hWnd; public int uID; public int uFlags; public int uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState; public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern bool Shell_NotifyIcon(int msg, ref NOTIFYICONDATA d);
    public const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    public const int NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    [DllImport("user32.dll")] public static extern uint RegisterWindowMessage(string s);

    [DllImport("user32.dll")] static extern IntPtr CreateIcon(IntPtr hInst, int w, int h, byte planes, byte bpp, byte[] andBits, byte[] xorBits);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);

    /// <summary>HICON from BGRA (not premultiplied) pixels.</summary>
    public static IntPtr IconFromBgra(int w, int h, byte[] bgra)
    {
        var and = new byte[((w + 15) / 16 * 2) * h]; // all 0: the alpha channel is used
        return CreateIcon(IntPtr.Zero, w, h, 1, 32, and, bgra);
    }

    // ---------- Windows ----------
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr h, int idx);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT v, int size);

    /// <summary>The real visible bounds of a window (without shadow).</summary>
    public static RECT WindowBounds(IntPtr h)
    {
        if (DwmGetWindowAttribute(h, 9 /*DWMWA_EXTENDED_FRAME_BOUNDS*/, out RECT r, Marshal.SizeOf<RECT>()) == 0 && r.W > 0) return r;
        GetWindowRect(h, out r); return r;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string dev, int mode, ref DEVMODE dm);

    /// <summary>Refresh rate of a monitor (Hz).</summary>
    public static int RefreshRate(string device)
    {
        try
        {
            var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(device, -1 /*ENUM_CURRENT_SETTINGS*/, ref dm) && dm.dmDisplayFrequency > 1) return dm.dmDisplayFrequency;
        }
        catch { }
        return 60;
    }

    public record WinInfo(IntPtr Hwnd, string Title, string Process)
    {
        public string Display => string.IsNullOrEmpty(Process) ? Title : $"{Title}  ·  {Process}";
        public override string ToString() => Display;
    }

    public static List<WinInfo> ListWindows()
    {
        var list = new List<WinInfo>();
        uint self = (uint)Environment.ProcessId;
        var names = new Dictionary<uint, string>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            if (GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero) return true;
            long ex = (long)GetWindowLongPtr(h, -20);
            if ((ex & 0x80) != 0) return true; // WS_EX_TOOLWINDOW
            if (DwmGetWindowAttribute(h, 14 /*DWMWA_CLOAKED*/, out int cloaked, 4) == 0 && cloaked != 0) return true;
            int len = GetWindowTextLength(h);
            if (len == 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(h, sb, sb.Capacity);
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == self) return true;
            if (!GetClientRect(h, out var rc) || rc.W < 40 || rc.H < 40) return true;
            if (!names.TryGetValue(pid, out var pn))
            {
                try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); pn = p.ProcessName; } catch { pn = ""; }
                names[pid] = pn;
            }
            if (pn == "TextInputHost") return true;
            list.Add(new WinInfo(h, sb.ToString(), pn));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    // ---------- Monitors ----------
    delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX { public int cbSize; public RECT rcMonitor; public RECT rcWork; public int dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFOEX mi);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);

    public class MonitorInfo
    {
        public string Device; public RECT Bounds; public RECT Work; public bool Primary; public int Index;
        public int DxgiAdapter = -1, DxgiOutput = -1;
        public int Hz = 60;
        public string Display => Loc.F(Primary ? "src.monitorPrimary" : "src.monitor", Index + 1) + $"  ·  {Bounds.W}×{Bounds.H}";
        public override string ToString() => Display;
    }

#if LOCAL_TESTS
    internal static List<MonitorInfo> TestMonitors;
#endif
    public static List<MonitorInfo> ListMonitors()
    {
#if LOCAL_TESTS
        if (TestMonitors != null) return TestMonitors;
#endif
        var list = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hm, IntPtr hdc, ref RECT r, IntPtr d) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hm, ref mi))
                list.Add(new MonitorInfo { Device = mi.szDevice, Bounds = mi.rcMonitor, Work = mi.rcWork, Primary = (mi.dwFlags & 1) != 0, Hz = RefreshRate(mi.szDevice) });
            return true;
        }, IntPtr.Zero);
        list = list.OrderByDescending(m => m.Primary).ThenBy(m => m.Bounds.Left).ToList();
        for (int i = 0; i < list.Count; i++) list[i].Index = i;
        try
        {
            foreach (var (a, o, dev) in DxgiOutputs())
            {
                var m = list.FirstOrDefault(x => string.Equals(x.Device, dev, StringComparison.OrdinalIgnoreCase));
                if (m != null && m.DxgiAdapter < 0) { m.DxgiAdapter = a; m.DxgiOutput = o; }
            }
        }
        catch { }
        return list;
    }

    // ---------- DXGI (adapter/output mapping for ddagrab) ----------
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1 f);

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGIFactory1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        [PreserveSig] int EnumAdapters(uint i, out IDXGIAdapter a);
    }
    [ComImport, Guid("2411e7e1-12ac-4ccf-bd14-9798e8534dc0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGIAdapter
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        [PreserveSig] int EnumOutputs(uint i, out IDXGIOutput o);
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DXGI_OUTPUT_DESC { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName; public RECT Desktop; public int Attached; public int Rotation; public IntPtr Monitor; }
    [ComImport, Guid("ae02eedb-c735-4690-8d52-5a8dc20213aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGIOutput
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        [PreserveSig] int GetDesc(out DXGI_OUTPUT_DESC d);
    }

    static IEnumerable<(int adapter, int output, string device)> DxgiOutputs()
    {
        var res = new List<(int, int, string)>();
        var iid = typeof(IDXGIFactory1).GUID;
        if (CreateDXGIFactory1(ref iid, out var f) != 0) return res;
        try
        {
            for (uint a = 0; f.EnumAdapters(a, out var adapter) == 0; a++)
            {
                try
                {
                    for (uint o = 0; adapter.EnumOutputs(o, out var op) == 0; o++)
                    {
                        if (op.GetDesc(out var d) == 0) res.Add(((int)a, (int)o, d.DeviceName));
                        Marshal.ReleaseComObject(op);
                    }
                }
                finally { Marshal.ReleaseComObject(adapter); }
            }
        }
        finally { Marshal.ReleaseComObject(f); }
        return res;
    }

    // ---------- Windows startup ----------
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = AppPaths.AppId;
    public static bool GetAutoStart()
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunName) is string;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int SetCurrentProcessExplicitAppUserModelID(string id);

    public static void SetAutoStart(bool on)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(RunName, $"\"{Environment.ProcessPath}\" --tray");
        else k.DeleteValue(RunName, false);
    }
}
