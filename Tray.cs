using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Capture;

/// <summary>Shell_NotifyIcon based tray icon + message window for global shortcuts (no WinForms needed).</summary>
sealed class Tray : IDisposable
{
    const int WM_TRAY = 0x8001;
    const int WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_LBUTTONDBLCLK = 0x0203;
    readonly HwndSource src;
    readonly uint taskbarCreated;
    IntPtr iconIdle, iconRec, current;
    string tip = "Capture";
    bool added;

    public event Action LeftClick;
    public event Action RightClick;
    public event Action<int> Hotkey;
    public IntPtr Handle => src.Handle;

    public Tray()
    {
        var p = new HwndSourceParameters("CreapsCaptureTray") { Width = 0, Height = 0, WindowStyle = unchecked((int)0x80000000) /*WS_POPUP*/, ExtendedWindowStyle = 0x80 /*TOOLWINDOW*/ };
        src = new HwndSource(p);
        src.AddHook(WndProc);
        taskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
        iconIdle = MakeIcon(false);
        iconRec = MakeIcon(true);
        current = iconIdle;
        Add();
    }

    void Add()
    {
        var d = Data(Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP | Native.NIF_SHOWTIP);
        added = Native.Shell_NotifyIcon(Native.NIM_ADD, ref d);
        d.uVersion = 4;
        Native.Shell_NotifyIcon(Native.NIM_SETVERSION, ref d);
    }

    Native.NOTIFYICONDATA Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<Native.NOTIFYICONDATA>(), hWnd = src.Handle, uID = 1, uFlags = flags,
        uCallbackMessage = WM_TRAY, hIcon = current, szTip = tip, szInfo = "", szInfoTitle = "",
    };

    public void SetRecording(bool rec, string tooltip)
    {
        current = rec ? iconRec : iconIdle;
        tip = tooltip.Length > 120 ? tooltip[..120] : tooltip;
        var d = Data(Native.NIF_ICON | Native.NIF_TIP | Native.NIF_SHOWTIP);
        Native.Shell_NotifyIcon(Native.NIM_MODIFY, ref d);
    }

    public void SetTip(string tooltip)
    {
        tip = tooltip.Length > 120 ? tooltip[..120] : tooltip;
        var d = Data(Native.NIF_TIP | Native.NIF_SHOWTIP);
        Native.Shell_NotifyIcon(Native.NIM_MODIFY, ref d);
    }

    public void Balloon(string title, string text)
    {
        var d = Data(Native.NIF_INFO);
        d.szInfoTitle = title.Length > 60 ? title[..60] : title;
        d.szInfo = text.Length > 250 ? text[..250] : text;
        d.dwInfoFlags = 0x10; // NIIF_NOSOUND
        Native.Shell_NotifyIcon(Native.NIM_MODIFY, ref d);
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == WM_TRAY)
        {
            int ev = (int)((long)l & 0xFFFF);
            if (ev == WM_LBUTTONUP) LeftClick?.Invoke();
            else if (ev == WM_RBUTTONUP || ev == 0x007B /*WM_CONTEXTMENU*/) RightClick?.Invoke();
            handled = true;
        }
        else if (msg == Native.WM_HOTKEY)
        {
            Hotkey?.Invoke((int)w);
            handled = true;
        }
        else if (msg == taskbarCreated && taskbarCreated != 0)
        {
            Add(); // Explorer restarted
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);

    /// <summary>
    /// Tray icon from the app icon (app.ico) at the tray size of this screen; while recording a white stop square
    /// is drawn on the record button.
    /// </summary>
    static IntPtr MakeIcon(bool rec)
    {
        int S = Math.Clamp(GetSystemMetrics(49 /*SM_CXSMICON*/), 16, 64);
        var dv = new DrawingVisual();
        using (var g = dv.RenderOpen())
        {
            g.DrawImage(AppIcon.Frame(S), new Rect(0, 0, S, S));
            if (rec)
            {
                double q = S * 0.36;
                g.DrawRoundedRectangle(Brushes.White, null, new Rect((S - q) / 2, (S - q) / 2 - S * 0.02, q, q), S * 0.07, S * 0.07);
            }
        }
        var rtb = new RenderTargetBitmap(S, S, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var px = new byte[S * S * 4];
        rtb.CopyPixels(px, S * 4, 0);
        // Pbgra → straight BGRA (top to bottom, CreateIcon DDB order)
        var bgra = new byte[px.Length];
        for (int i = 0; i < px.Length; i += 4)
        {
            byte a = px[i + 3];
            if (a > 0 && a < 255)
            {
                bgra[i] = (byte)Math.Min(255, px[i] * 255 / a);
                bgra[i + 1] = (byte)Math.Min(255, px[i + 1] * 255 / a);
                bgra[i + 2] = (byte)Math.Min(255, px[i + 2] * 255 / a);
            }
            else { bgra[i] = px[i]; bgra[i + 1] = px[i + 1]; bgra[i + 2] = px[i + 2]; }
            bgra[i + 3] = a;
        }
        return Native.IconFromBgra(S, S, bgra);
    }

    public void Dispose()
    {
        if (added) { var d = Data(0); Native.Shell_NotifyIcon(Native.NIM_DELETE, ref d); added = false; }
        Native.DestroyIcon(iconIdle); Native.DestroyIcon(iconRec);
        src.Dispose();
    }
}
