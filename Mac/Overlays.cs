using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Capture;

/// <summary>Borderless transparent windows over the screen.</summary>
static class Overlay
{
    public static readonly FontFamily Mono = new("Menlo, Consolas, monospace");
    static readonly Dictionary<StandardCursorType, Cursor> Cursors = new();
    public static Cursor Cursor(StandardCursorType t) => Cursors.TryGetValue(t, out var c) ? c : Cursors[t] = new Cursor(t);
    public static IBrush Brush(uint argb) => new SolidColorBrush(Color.FromUInt32(argb));

    public static void Setup(Window w, string title, bool activate)
    {
        w.Title = title; w.WindowDecorations = WindowDecorations.None; w.Background = Brushes.Transparent; w.TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        w.Topmost = true; w.ShowInTaskbar = false; w.CanResize = false; w.ShowActivated = activate; w.WindowStartupLocation = WindowStartupLocation.Manual;
    }

    /// <summary>
    /// For windows over the menu bar and the Dock: Avalonia cuts a window that isn't shown yet to the part of the screen between them,
    /// so size and place are given again once it is there.
    /// </summary>
    public static void Cover(Window w, Rect r) { Place(w, r); w.Opened += (_, _) => Place(w, r); }

    public static void Place(Window w, Rect r) { w.Position = new PixelPoint((int)Math.Round(r.X), (int)Math.Round(r.Y)); w.Width = r.Width; w.Height = r.Height; }
}

/// <summary>Small indicator while recording: time, source, sound, stop and cancel. Stays out of the picture.</summary>
public sealed class PillWindow : Window
{
    readonly RecordingSession sess;
    readonly TextBlock time = new() { Text = "00:00", FontFamily = Overlay.Mono, FontSize = 13.5, MinWidth = 44, VerticalAlignment = VerticalAlignment.Center };
    readonly Ellipse dot = new() { Width = 10, Height = 10, Fill = Ui.Res("Rec"), VerticalAlignment = VerticalAlignment.Center };
    readonly GlyphIcon mic = Ui.Icon("\uE720", 14), sys = Ui.Icon("\uE767", 14);
    readonly Button stop, cancel;
    readonly DispatcherTimer blink;
    readonly MacDisplay home;
    bool live;

    public PillWindow(RecordingSession s, CaptureTarget t, MacDisplay display)
    {
        sess = s; home = display;
        Overlay.Setup(this, Loc.T("pill.title"), activate: false);
        var source = Ui.Text(t.Kind switch
        {
            SourceKind.All => Loc.T("src.all"), SourceKind.Screen => Loc.F("src.monitor", t.Display.Index + 1),
            SourceKind.Window or SourceKind.Region => t.Title, _ => Loc.T("src.audio"),
        }, 11, "TextDim");
        source.MaxWidth = 160;
        stop = Ui.Button(null, "", async () => await App.Me.StopRecording(), "icon", Loc.T("pill.stop"));
        stop.Content = new Border { Width = 11, Height = 11, CornerRadius = new CornerRadius(2), Background = Ui.Res("Rec") };
        cancel = Ui.Button("\uE711", null, Cancel, "icon", Loc.T("pill.cancel")); ((GlyphIcon)cancel.Content).Size = 11;
        foreach (var b in new[] { stop, cancel }) { b.Width = 30; b.Height = 28; }
        var row = Ui.Row(8, dot, time, source, mic, sys, new Border { Width = 1, Height = 18, Background = Overlay.Brush(0x33FFFFFF) }, Ui.Row(0, stop, cancel));
        var shell = new Border
        {
            Background = Overlay.Brush(0xFF141519), BorderBrush = Overlay.Brush(0x40FFFFFF), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(19), Height = 38,
            Padding = new Thickness(12, 0, 5, 0), Child = row,
        };
        shell.PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        Content = shell;
        SetBusy();
        blink = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        var clock = Stopwatch.StartNew();
        blink.Tick += (_, _) => dot.Opacity = 0.625 + 0.375 * Math.Cos(clock.Elapsed.TotalSeconds * Math.PI / 0.8);
        Fit();
        Opened += (_, _) => blink.Start();
        Closed += (_, _) => blink.Stop();
    }

    public void Open() => MacNative.Show(this, MacNative.LevelStatus);

    void Fit()
    {
        var c = (Control)Content;
        c.Measure(Size.Infinity);
        double w = Math.Ceiling(c.DesiredSize.Width), x = Position.X + (Width > 0 ? Width - w : 0) / 2;
        if (!IsVisible) Overlay.Place(this, new Rect(home.Bounds.X + (home.Bounds.Width - w) / 2, home.Bounds.Y + 44, w, 38));   // below the menu bar (and the notch)
        else { Position = new PixelPoint((int)x, Position.Y); Width = w; }
    }

    /// <summary>The first picture has arrived.</summary>
    public void Recording()
    {
        live = true;
        stop.IsEnabled = cancel.IsEnabled = true;
        mic.Opacity = sess.HasMic ? 1 : 0.25; sys.Opacity = sess.HasSys ? 1 : 0.25;
        ToolTip.SetTip(mic, Loc.T(sess.HasMic ? "pill.micOn" : "pill.micOff")); ToolTip.SetTip(sys, Loc.T(sess.HasSys ? "pill.sysOn" : "pill.sysOff"));
        UpdateTime();
    }

    public void UpdateTime()
    {
        if (!live) return;
        var t = sess.Elapsed;
        int before = time.Text.Length;
        time.Text = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
        if (time.Text.Length != before) Fit();
    }

    public void SetBusy() { live = false; time.Text = "…"; stop.IsEnabled = cancel.IsEnabled = false; }

    async void Cancel()
    {
        if (await Dialog.Show(null, Loc.T("pill.cancelTitle"), Loc.T("pill.cancelText"), Loc.T("common.delete"), Loc.T("common.cancel"))) await App.Me.AbortRecording();
    }
}

/// <summary>Thin frame around the recorded area; clicks go through it and it stays out of the picture.</summary>
public sealed class RegionFrame : Window
{
    public RegionFrame(Rect region)
    {
        Overlay.Setup(this, "Capture", activate: false);
        IsHitTestVisible = false;
        Content = new Border { BorderBrush = Ui.Res("Rec"), BorderThickness = new Thickness(2) };
        Overlay.Cover(this, region.Inflate(3));
    }
    public void Open() => MacNative.Show(this, MacNative.LevelStatus, clickThrough: true, shadow: false);
}

/// <summary>3-2-1 countdown in the middle of the screen before recording. Esc or a right click cancels.</summary>
public sealed class CountdownWindow : Window
{
    sealed class Badge : Control
    {
        public double Time; public int Seconds = 3;
        public override void Render(DrawingContext dc)
        {
            double left = Math.Max(0.0001, Seconds - Time), frac = Time - Math.Floor(Time);
            var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
            double pop = Math.Min(1, frac / 0.3), scale = 0.86 + 0.14 * (1 - Math.Pow(1 - pop, 3));   // each number grows into place
            using var _ = dc.PushTransform(Matrix.CreateTranslation(-c.X, -c.Y) * Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(c.X, c.Y));
            dc.DrawRectangle(Overlay.Brush(0xE613151A), null, new RoundedRect(new Rect(c.X - 115, c.Y - 115, 230, 230), 115), new BoxShadows(new BoxShadow { Blur = 40, Color = Color.FromUInt32(0x99000000) }));
            dc.DrawEllipse(null, new Pen(Overlay.Brush(0x30FFFFFF), 6), c, 102, 102);
            double a = -Math.PI / 2 + Math.Clamp(1 - frac, 0.0001, 0.9999) * 2 * Math.PI;
            var g = new StreamGeometry();
            using (var s = g.Open()) { s.BeginFigure(new Point(c.X, c.Y - 102), false); s.ArcTo(new Point(c.X + 102 * Math.Cos(a), c.Y + 102 * Math.Sin(a)), new Size(102, 102), 0, 1 - frac > 0.5, SweepDirection.Clockwise); s.EndFigure(false); }
            var accent = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative), GradientStops = { new GradientStop(Color.Parse("#9A7BFF"), 0), new GradientStop(Color.Parse("#5E9BFF"), 1) } };
            dc.DrawGeometry(null, new Pen(accent, 6, lineCap: PenLineCap.Round), g);
            void Say(string t, double size, FontWeight weight, IBrush b, double y, double dx = 0)
            {
                var f = new FormattedText(t, Loc.Culture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, weight), size, b);
                dc.DrawText(f, new Point(c.X - f.Width / 2 + dx, y - f.Height / 2));
            }
            Say(((int)Math.Ceiling(left)).ToString(), 108, FontWeight.SemiBold, Brushes.White, c.Y - 4);
            Say(Loc.T("countdown.cancel"), 12.5, FontWeight.Normal, Overlay.Brush(0x99FFFFFF), c.Y + 66);
            dc.DrawEllipse(Ui.Res("Rec"), null, new Point(c.X - 20, c.Y - 64), 4, 4);
            Say(Loc.T("countdown.rec"), 11, FontWeight.SemiBold, Overlay.Brush(0xB0FFFFFF), c.Y - 64, 7);
        }
    }

    readonly TaskCompletionSource<bool> done = new();
    readonly Badge badge = new();
    readonly DispatcherTimer timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };

    CountdownWindow(int seconds, MacDisplay display)
    {
        Overlay.Setup(this, "Capture", activate: true);
        badge.Seconds = seconds;
        Content = new Border { Background = Overlay.Brush(0x40000000), Child = badge };   // slightly dims the screen
        Overlay.Cover(this, display.Bounds);
        var sw = new Stopwatch();
        timer.Tick += (_, _) => { badge.Time = sw.Elapsed.TotalSeconds; if (badge.Time >= seconds) Finish(true); else badge.InvalidateVisual(); };
        Opened += (_, _) => { Activate(); sw.Start(); timer.Start(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Finish(false); };
        PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed) Finish(false); };
        Closed += (_, _) => { timer.Stop(); done.TrySetResult(false); };
    }

    public void Cancel() => Finish(false);
    void Finish(bool ok) { timer.Stop(); if (done.TrySetResult(ok)) Close(); }

    /// <summary>Shows the countdown; true when it completes, false when cancelled.</summary>
    public static async Task<bool> Run(int seconds, MacDisplay display, Action<CountdownWindow> created = null)
    {
        var back = MacSystem.RememberFront();
        var w = new CountdownWindow(seconds, display);
        created?.Invoke(w);
        MacNative.Show(w, MacNative.LevelOverlay, shadow: false);
        bool ok = await w.done.Task;
        back();
        await Task.Delay(120);   // let the window disappear before the first picture
        return ok;
    }
}
