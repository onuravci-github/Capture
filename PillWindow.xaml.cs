using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Capture;

/// <summary>Small indicator shown while recording; excluded from screen capture.</summary>
public partial class PillWindow : Window
{
    readonly RecordingSession sess;
    readonly CaptureTarget target;
    public bool Excluded;

    public PillWindow(RecordingSession s, CaptureTarget t)
    {
        InitializeComponent();
        sess = s; target = t;
        SrcText.Text = t.Kind switch
        {
            SourceKind.All => Loc.T("src.all"),
            SourceKind.Screen => Loc.F("src.monitor", (t.Monitor?.Index ?? 0) + 1),
            SourceKind.Window => t.Title,
            SourceKind.Region => t.Title,
            _ => Loc.T("src.audio"),
        };
        MicIc.Opacity = s.HasMic ? 1 : 0.25;
        SysIc.Opacity = s.HasSys ? 1 : 0.25;
        MicIc.ToolTip = Loc.T(s.HasMic ? "pill.micOn" : "pill.micOff");
        SysIc.ToolTip = Loc.T(s.HasSys ? "pill.sysOn" : "pill.sysOff");
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            Excluded = Native.Exclude(h, "indicator");
        };
        Loaded += (_, _) => Place();
        // Non-layered window: round the corners with a region (again when the size changes)
        SizeChanged += (_, _) =>
        {
            var hh = new WindowInteropHelper(this).Handle;
            if (hh == IntPtr.Zero) return;
            double k = VisualTreeHelper.GetDpi(this).DpiScaleX;
            Native.RoundWindow(hh, (int)Math.Round(19 * k));
        };
    }

    void Place()
    {
        if (App.Offscreen) { Left = -20000; Top = 0; return; }
        var h = new WindowInteropHelper(this).Handle;
        Native.GetWindowRect(h, out var r);
        Native.RECT area;
        if (target.Kind == SourceKind.Screen && target.Monitor != null) area = target.Monitor.Work;
        else
        {
            var mons = Native.ListMonitors();
            area = (mons.FirstOrDefault(m => m.Primary) ?? mons[0]).Work;
        }
        int x = area.Left + (area.W - r.W) / 2;
        int y = area.Top + 6;
        Native.SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010); // NOSIZE|NOZORDER|NOACTIVATE
    }

    public void UpdateTime()
    {
        var t = sess.Elapsed;
        Time.Text = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
    }

    public void SetBusy()
    {
        Time.Text = "…";
        StopBtn.IsEnabled = CancelBtn.IsEnabled = false;
    }

    void Drag(object s, MouseButtonEventArgs e) { try { DragMove(); } catch { } }
    async void Stop_Click(object s, RoutedEventArgs e) => await App.Me.StopRecording();
    async void Cancel_Click(object s, RoutedEventArgs e)
    {
        if (Dialog.Show(this, Loc.T("pill.cancelTitle"), Loc.T("pill.cancelText"), Loc.T("common.delete"), Loc.T("common.cancel"))) await App.Me.AbortRecording();
    }
}
