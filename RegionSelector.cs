using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Capture;

/// <summary>
/// Dims all screens and lets the user choose the recording area: draw, drag inside to move, resize from corners/edges.
/// Enter / double-click confirms, Esc / right click cancels. Opened for a recording it waits with a Start button (the recording
/// shortcut works like it). The result is in physical pixel (virtual screen) coordinates.
/// </summary>
sealed partial class RegionSelector : Window
{
    readonly Native.RECT virt;
    readonly Canvas canvas = new() { Background = Brushes.Transparent };
    readonly Path dim;
    readonly Rectangle selFill, selLine;
    readonly Rectangle[] handles = new Rectangle[8];
    readonly Border sizeTag, hint, toolbar;
    readonly TextBlock sizeText;
    double scale = 1;
    Rect sel = Rect.Empty;     // DIP, inside the window
    Rect initialPhys;          // initial selection (physical)
    enum Mode { None, New, Move, Resize }
    Mode mode;
    int handle = -1;
    Point anchor;
    Rect startSel;

    public Native.RECT? Result { get; private set; }

    readonly bool snip; // screenshot mode: selection on a frozen screen, even size not required

    /// <param name="record">Confirming starts a recording: says so on the button and in the hint, with the shortcut that does the same.</param>
    public RegionSelector(Native.RECT? initial, BitmapSource frozen = null, bool record = false, string recordKey = null)
    {
        virt = Native.VirtualScreen();
        snip = frozen != null;
        if (initial is { } r && r.W > 0) initialPhys = new Rect(r.Left, r.Top, r.W, r.H);
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        Topmost = true; ShowInTaskbar = false; ResizeMode = ResizeMode.NoResize;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Cursor = Cursors.Cross;
        var app = Application.Current;
        var accent = (Brush)app.FindResource("Accent");

        dim = new Path { Fill = new SolidColorBrush(Color.FromArgb(0x8C, 0x05, 0x06, 0x0A)), IsHitTestVisible = false };
        selFill = new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(0x01, 0xFF, 0xFF, 0xFF)), Cursor = Cursors.SizeAll };
        selLine = new Rectangle { Stroke = accent, StrokeThickness = 2, IsHitTestVisible = false };
        canvas.Children.Add(dim);
        canvas.Children.Add(selFill);
        canvas.Children.Add(selLine);
        var cursors = new[] { Cursors.SizeNWSE, Cursors.SizeNS, Cursors.SizeNESW, Cursors.SizeWE, Cursors.SizeNWSE, Cursors.SizeNS, Cursors.SizeNESW, Cursors.SizeWE };
        for (int i = 0; i < 8; i++)
        {
            handles[i] = new Rectangle { Width = 10, Height = 10, Fill = Brushes.White, Stroke = accent, StrokeThickness = 1.5, RadiusX = 2, RadiusY = 2, Cursor = cursors[i], Tag = i };
            canvas.Children.Add(handles[i]);
        }
        sizeText = new TextBlock { Foreground = Brushes.White, FontSize = 12, FontFamily = new FontFamily("Consolas") };
        sizeTag = new Border { Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x15, 0x17, 0x1C)), CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 3, 7, 3), Child = sizeText, IsHitTestVisible = false };
        canvas.Children.Add(sizeTag);

        var hintText = new TextBlock
        {
            Foreground = Brushes.White, FontSize = 13,
            Text = record ? Loc.F("region.hintRec", string.IsNullOrEmpty(recordKey) ? "Enter" : "Enter / " + recordKey) : Loc.T(snip ? "region.hintShot" : "region.hint"),
        };
        hint = new Border { Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x15, 0x17, 0x1C)), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 10, 16, 10), Child = hintText, IsHitTestVisible = false,
                            BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1) };
        canvas.Children.Add(hint);

        var ok = new Button { Content = "✓  " + Loc.T(snip ? "region.takeEdit" : "region.use"), Style = (Style)app.FindResource("AccentButton"), Height = 30, Cursor = Cursors.Hand };
        if (record)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            row.Children.Add(new TextBlock { Text = Loc.T("main.start"), VerticalAlignment = VerticalAlignment.Center });
            if (!string.IsNullOrEmpty(recordKey)) row.Children.Add(new TextBlock { Text = recordKey, FontSize = 11, FontWeight = FontWeights.Normal, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 1, 0, 0) });
            ok.Content = row; ok.Style = (Style)app.FindResource("RecordButton");
        }
        ok.Click += (_, _) => Confirm();
        var cancel = new Button { Content = Loc.T("common.cancel"), Height = 30, Margin = new Thickness(6, 0, 0, 0), Cursor = Cursors.Hand };
        cancel.Click += (_, _) => Close();
        var full = new Button { Content = Loc.T("region.full"), Height = 30, Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Hand, ToolTip = Loc.T("region.fullTip") };
        full.Click += (_, _) => { var m = MonUnderCursor(); sel = ToDip(new Rect(m.Bounds.Left, m.Bounds.Top, m.Bounds.W, m.Bounds.H)); Update(); };
        toolbar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x15, 0x17, 0x1C)), CornerRadius = new CornerRadius(9), Padding = new Thickness(5),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1), Cursor = Cursors.Arrow,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { full, ok, cancel } },
        };
        canvas.Children.Add(toolbar);
        Content = canvas;
        if (snip) canvas.Background = new ImageBrush(frozen) { Stretch = Stretch.Fill };

        SourceInitialized += (_, _) =>
        {
            if (App.Offscreen) { double d = VisualTreeHelper.GetDpi(this).DpiScaleX / App.TestScale; Native.PlaceWindow(this, new() { Left = -30000, Top = 0, Right = -30000 + (int)Math.Round(virt.W * d), Bottom = (int)Math.Round(virt.H * d) }, noActivate: true); }
            else Native.PlaceWindow(this, virt);
        };
        Loaded += (_, _) =>
        {
            scale = App.Offscreen ? App.TestScale : VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (!initialPhys.IsEmpty)
            {
                var r = ToDip(initialPhys);
                r.Intersect(new Rect(0, 0, ActualWidth, ActualHeight));
                if (r.Width > 8 && r.Height > 8) sel = r;
            }
            Update();
            if (!App.Offscreen) Native.ForceForeground(this);
            Keyboard.Focus(this);
        };
        SizeChanged += (_, _) => Update();
        PreviewMouseLeftButtonDown += OnDown;
        PreviewMouseMove += OnMove;
        PreviewMouseLeftButtonUp += OnUp;
        MouseRightButtonUp += (_, _) => Close();
        KeyDown += OnKey;
    }

    readonly List<Native.MonitorInfo> mons = Native.ListMonitors();
    string hintOn;
    Native.MonitorInfo MonUnderCursor()
    {
        Native.GetCursorPos(out var p);
        return mons.FirstOrDefault(m => p.X >= m.Bounds.Left && p.X < m.Bounds.Right && p.Y >= m.Bounds.Top && p.Y < m.Bounds.Bottom) ?? mons.FirstOrDefault(m => m.Primary) ?? mons[0];
    }

    /// <summary>For tests: set the selection directly in physical coordinates.</summary>
    public void SetSelection(Native.RECT r) { sel = ToDip(new Rect(r.Left, r.Top, r.W, r.H)); Update(); }

    Rect ToDip(Rect phys) => new((phys.X - virt.Left) / scale, (phys.Y - virt.Top) / scale, phys.Width / scale, phys.Height / scale);

    Native.RECT ToPhys(Rect dip)
    {
        int x = (int)Math.Round(dip.X * scale) + virt.Left, y = (int)Math.Round(dip.Y * scale) + virt.Top;
        int w = (int)Math.Round(dip.Width * scale), h = (int)Math.Round(dip.Height * scale);
        if (!snip) { w = w / 2 * 2; h = h / 2 * 2; } // the encoder needs even sizes
        // Keep it inside the virtual screen
        x = Math.Clamp(x, virt.Left, virt.Right - 2); y = Math.Clamp(y, virt.Top, virt.Bottom - 2);
        w = Math.Min(w, virt.Right - x); h = Math.Min(h, virt.Bottom - y);
        if (!snip) { w = w / 2 * 2; h = h / 2 * 2; }
        return new Native.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    void Update()
    {
        double W = ActualWidth, H = ActualHeight;
        if (W <= 0) return;
        var full = new RectangleGeometry(new Rect(0, 0, W, H));
        bool has = !sel.IsEmpty && sel.Width >= 2 && sel.Height >= 2;
        dim.Data = has ? new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(sel)) : full;
        var vis = has ? Visibility.Visible : Visibility.Collapsed;
        selFill.Visibility = selLine.Visibility = sizeTag.Visibility = toolbar.Visibility = vis;
        foreach (var h in handles) h.Visibility = vis;

        // Hint: top middle of the screen under the mouse
        var mon = MonUnderCursor(); hintOn = mon.Device;
        var md = ToDip(new Rect(mon.Bounds.Left, mon.Bounds.Top, mon.Bounds.W, mon.Bounds.H));
        hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(hint, md.X + (md.Width - hint.DesiredSize.Width) / 2);
        Canvas.SetTop(hint, md.Y + 24);
        hint.Opacity = has && sel.Top < md.Y + 80 && sel.Left < md.X + md.Width / 2 + 400 ? 0.35 : 1;

        if (!has) return;
        Put(selFill, sel); Put(selLine, Rect.Inflate(sel, 1, 1));
        double cx = sel.X + sel.Width / 2, cy = sel.Y + sel.Height / 2;
        var pts = new[] { (sel.Left, sel.Top), (cx, sel.Top), (sel.Right, sel.Top), (sel.Right, cy), (sel.Right, sel.Bottom), (cx, sel.Bottom), (sel.Left, sel.Bottom), (sel.Left, cy) };
        for (int i = 0; i < 8; i++) { Canvas.SetLeft(handles[i], pts[i].Item1 - 5); Canvas.SetTop(handles[i], pts[i].Item2 - 5); }

        var p = ToPhys(sel);
        sizeText.Text = $"{p.W} × {p.H}";
        sizeTag.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double ty = sel.Top - sizeTag.DesiredSize.Height - 8;
        if (ty < 4) ty = sel.Top + 8;
        Canvas.SetLeft(sizeTag, Math.Max(4, sel.Left)); Canvas.SetTop(sizeTag, ty);

        toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        // On the screen the area is on: with screens of different heights the end of the window may not be visible anywhere
        double tw = toolbar.DesiredSize.Width, th = toolbar.DesiredSize.Height;
        int mx = p.Left + p.W / 2, my = p.Top + p.H / 2;
        var on = mons.FirstOrDefault(m => mx >= m.Bounds.Left && mx < m.Bounds.Right && my >= m.Bounds.Top && my < m.Bounds.Bottom) ?? mon;
        var od = ToDip(new Rect(on.Bounds.Left, on.Bounds.Top, on.Bounds.W, on.Bounds.H));
        double bx = Math.Clamp(sel.Right - tw, od.X + 6, Math.Max(od.X + 6, od.Right - tw - 6));
        double by = sel.Bottom + 10;
        if (by + th > od.Bottom - 6) by = Math.Clamp(sel.Bottom - th - 10, od.Y + 6, Math.Max(od.Y + 6, od.Bottom - th - 6));
        Canvas.SetLeft(toolbar, bx); Canvas.SetTop(toolbar, by);
    }

    static void Put(FrameworkElement e, Rect r) { Canvas.SetLeft(e, r.X); Canvas.SetTop(e, r.Y); e.Width = Math.Max(0, r.Width); e.Height = Math.Max(0, r.Height); }

    void OnDown(object s, MouseButtonEventArgs e)
    {
        if (IsInToolbar(e.OriginalSource as DependencyObject)) return;
        var p = e.GetPosition(canvas);
        if (e.ClickCount == 2 && !sel.IsEmpty && sel.Contains(p)) { Confirm(); e.Handled = true; return; }
        anchor = p; startSel = sel;
        if (e.OriginalSource is Rectangle r && r.Tag is int hi) { mode = Mode.Resize; handle = hi; }
        else if (!sel.IsEmpty && sel.Contains(p)) mode = Mode.Move;
        else { mode = Mode.New; sel = new Rect(p, p); }
        canvas.CaptureMouse();
        e.Handled = true;
        Update();
    }

    bool IsInToolbar(DependencyObject d)
    {
        for (; d != null; d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d)) if (d == toolbar) return true;
        return false;
    }

    void OnMove(object s, MouseEventArgs e)
    {
        if (mode == Mode.None)
        {
            var here = MonUnderCursor(); // the hint goes along to the screen with the mouse
            if (here.Device != hintOn) Update();
            return;
        }
        var p = e.GetPosition(canvas);
        double W = ActualWidth, H = ActualHeight;
        p = new Point(Math.Clamp(p.X, 0, W), Math.Clamp(p.Y, 0, H));
        switch (mode)
        {
            case Mode.New:
                sel = new Rect(anchor, p);
                break;
            case Mode.Move:
                double dx = p.X - anchor.X, dy = p.Y - anchor.Y;
                double nx = Math.Clamp(startSel.X + dx, 0, W - startSel.Width), ny = Math.Clamp(startSel.Y + dy, 0, H - startSel.Height);
                sel = new Rect(nx, ny, startSel.Width, startSel.Height);
                break;
            case Mode.Resize:
                double l = startSel.Left, t = startSel.Top, r = startSel.Right, b = startSel.Bottom;
                if (handle is 0 or 6 or 7) l = p.X;
                if (handle is 2 or 3 or 4) r = p.X;
                if (handle is 0 or 1 or 2) t = p.Y;
                if (handle is 4 or 5 or 6) b = p.Y;
                sel = new Rect(new Point(l, t), new Point(r, b));
                break;
        }
        Update();
    }

    void OnUp(object s, MouseButtonEventArgs e)
    {
        if (mode == Mode.None) return;
        mode = Mode.None; handle = -1;
        canvas.ReleaseMouseCapture();
        if (sel.Width < 8 || sel.Height < 8) sel = startSel; // accidental click
        Update();
    }

    void OnKey(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Key.Enter) { Confirm(); e.Handled = true; }
        else if (!sel.IsEmpty && e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
            double dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0, dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
            sel = (Keyboard.Modifiers & ModifierKeys.Control) != 0
                ? new Rect(sel.X, sel.Y, Math.Max(8, sel.Width + dx), Math.Max(8, sel.Height + dy))
                : new Rect(sel.X + dx, sel.Y + dy, sel.Width, sel.Height);
            Update(); e.Handled = true;
        }
    }

    public void Confirm()
    {
        if (sel.IsEmpty || sel.Width < 8 || sel.Height < 8) return;
        var p = ToPhys(sel);
        if (p.W < 16 || p.H < 16) return;
        Result = p;
        Close();
    }

    /// <summary>Opens the selector; returns the area if confirmed.</summary>
    public static Task<Native.RECT?> Pick(Native.RECT? initial, bool record = false, string recordKey = null, Action<RegionSelector> created = null)
    {
        var tcs = new TaskCompletionSource<Native.RECT?>();
        var w = new RegionSelector(initial, null, record, recordKey) { ShowActivated = !App.Offscreen };
        created?.Invoke(w);
        w.Closed += (_, _) => tcs.TrySetResult(w.Result);
        w.Show();
        return tcs.Task;
    }
}

/// <summary>Thin frame around the selected area while recording; passes clicks through and stays out of the recording.</summary>
sealed class RegionFrame : Window
{
    public bool Excluded;

    // Non-layered window + frame-shaped region, because layered windows cannot be excluded from capture
    public RegionFrame(Native.RECT region)
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = false; Background = (Brush)Application.Current.FindResource("Rec");
        Topmost = true; ShowInTaskbar = false; ShowActivated = false; ResizeMode = ResizeMode.NoResize; Focusable = false;
        // Keep the frame 3 px outside the area
        var r = new Native.RECT { Left = region.Left - 3, Top = region.Top - 3, Right = region.Right + 3, Bottom = region.Bottom + 3 };
        SourceInitialized += (_, _) =>
        {
            Native.MakeNoActivate(this);
            var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            Excluded = Native.Exclude(h, "region frame");
            if (App.Offscreen) { Left = -30000; Top = 0; Width = 200; Height = 100; }
            else Native.PlaceWindow(this, r, noActivate: true);
            Native.FrameWindow(h, 2);
        };
    }
}