using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Capture;

/// <summary>
/// Dims all displays and lets the user choose the recording area: draw, drag inside to move, resize from corners/edges.
/// Return / double click confirms, Esc / right click cancels. Opened for a recording it waits with a Start button (the recording
/// shortcut works like it). One window per display (a Mac window can't reach over two), so the
/// area lies on one display. The result is in global points.
/// </summary>
sealed class RegionSelector : Window
{
    readonly MacDisplay display;
    readonly List<RegionSelector> all;
    readonly TaskCompletionSource<Rect?> done;
    readonly Canvas canvas = new() { Background = Brushes.Transparent };
    readonly Avalonia.Controls.Shapes.Path dim = new() { Fill = Overlay.Brush(0x8C05060A), IsHitTestVisible = false };
    readonly Rectangle line = new() { Stroke = Ui.Res("Accent"), StrokeThickness = 2, IsHitTestVisible = false };
    readonly Rectangle[] handles = new Rectangle[8];
    readonly TextBlock sizeText = new() { Foreground = Brushes.White, FontSize = 12, FontFamily = Overlay.Mono };
    readonly Border sizeTag, hint, toolbar;
    Rect sel;
    enum Mode { None, New, Move, Resize }
    Mode mode; int handle = -1; Point anchor; Rect startSel;

    bool Has => sel.Width >= 2 && sel.Height >= 2;

    RegionSelector(MacDisplay d, List<RegionSelector> group, TaskCompletionSource<Rect?> result, Rect? initial, bool record, string recordKey)
    {
        display = d; all = group; done = result;
        Overlay.Setup(this, Loc.T("src.region"), activate: true);
        Overlay.Cover(this, d.Bounds);
        Cursor = Overlay.Cursor(StandardCursorType.Cross);
        canvas.Children.Add(dim); canvas.Children.Add(line);
        for (int i = 0; i < 8; i++) { handles[i] = new Rectangle { Width = 10, Height = 10, Fill = Brushes.White, Stroke = Ui.Res("Accent"), StrokeThickness = 1.5, RadiusX = 2, RadiusY = 2, IsHitTestVisible = false }; canvas.Children.Add(handles[i]); }
        sizeTag = new Border { Background = Overlay.Brush(0xE615171C), CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 3), Child = sizeText, IsHitTestVisible = false };
        var help = Ui.Text(record ? Loc.F("region.hintRec", string.IsNullOrEmpty(recordKey) ? "Return" : "Return / " + recordKey) : Loc.T("region.hint"), 13, wrap: true); help.Foreground = Brushes.White; help.MaxWidth = Math.Max(300, d.Bounds.Width - 120); help.TextAlignment = TextAlignment.Center;
        hint = new Border { Background = Overlay.Brush(0xEE15171C), BorderBrush = Overlay.Brush(0x30FFFFFF), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 10), Child = help, IsHitTestVisible = false };
        var ok = Ui.Button(null, Loc.T("region.use"), Confirm, "accent"); var no = Ui.Button(null, Loc.T("common.cancel"), Cancel);
        var full = Ui.Button(null, Loc.T("region.full"), () => { sel = new Rect(display.Bounds.Size); Refresh(); }, tip: Loc.T("region.fullTip"));
        if (record)
        {
            // confirming starts the recording: the button says so, with the shortcut that does the same
            ok.Classes.Remove("accent"); ok.Classes.Add("startrec");
            var row = Ui.Row(8, new Ellipse { Width = 10, Height = 10, Fill = Brushes.White, VerticalAlignment = VerticalAlignment.Center }, new TextBlock { Text = Loc.T("main.start"), VerticalAlignment = VerticalAlignment.Center });
            if (!string.IsNullOrEmpty(recordKey)) row.Children.Add(new TextBlock { Text = recordKey, FontSize = 13, Opacity = 0.9, VerticalAlignment = VerticalAlignment.Center });
            ok.Content = row;
        }
        foreach (var b in new[] { ok, no, full }) b.Height = 32;
        toolbar = new Border { Background = Overlay.Brush(0xF215171C), BorderBrush = Overlay.Brush(0x30FFFFFF), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(5), Cursor = Cursor.Default, Child = Ui.Row(6, full, no, ok) };
        canvas.Children.Add(sizeTag); canvas.Children.Add(hint); canvas.Children.Add(toolbar);
        Content = canvas;
        if (initial is { } r && d.Bounds.Contains(r)) sel = r.Translate(new Vector(-d.Bounds.X, -d.Bounds.Y));
        PointerPressed += OnDown; PointerMoved += OnMove; PointerReleased += OnUp;
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        Opened += (_, _) => { if (display.Id == MacNative.DisplayUnderMouse().Id) Activate(); Refresh(); };
        Closed += (_, _) => Cancel();   // one gone: all gone
    }

    void Refresh()
    {
        double W = display.Bounds.Width, H = display.Bounds.Height;
        var screen = new RectangleGeometry(new Rect(0, 0, W, H));
        dim.Data = Has ? new CombinedGeometry(GeometryCombineMode.Exclude, screen, new RectangleGeometry(sel)) : screen;
        line.IsVisible = sizeTag.IsVisible = toolbar.IsVisible = Has;
        foreach (var h in handles) h.IsVisible = Has;
        void At(Control c, double x, double y) { Canvas.SetLeft(c, x); Canvas.SetTop(c, y); }
        hint.Measure(Size.Infinity);
        At(hint, (W - hint.DesiredSize.Width) / 2, 48);   // below the menu bar
        hint.Opacity = Has && sel.Top < 110 ? 0.35 : 1;
        if (!Has) return;
        var o = sel.Inflate(1); At(line, o.X, o.Y); line.Width = o.Width; line.Height = o.Height;
        var pts = Handles(); for (int i = 0; i < 8; i++) At(handles[i], pts[i].X - 5, pts[i].Y - 5);
        var p = Pixels(); sizeText.Text = $"{p.Width} × {p.Height}";
        sizeTag.Measure(Size.Infinity);
        double ty = sel.Top - sizeTag.DesiredSize.Height - 8; if (ty < 4) ty = sel.Top + 8;
        At(sizeTag, Math.Max(4, sel.Left), ty);
        toolbar.Measure(Size.Infinity);
        double by = sel.Bottom + 10; if (by + toolbar.DesiredSize.Height > H - 6) by = Math.Max(6, sel.Bottom - toolbar.DesiredSize.Height - 10);
        At(toolbar, Math.Min(W - toolbar.DesiredSize.Width - 6, Math.Max(6, sel.Right - toolbar.DesiredSize.Width)), by);
    }

    Point[] Handles() { double cx = sel.Center.X, cy = sel.Center.Y; return [sel.TopLeft, new(cx, sel.Top), sel.TopRight, new(sel.Right, cy), sel.BottomRight, new(cx, sel.Bottom), sel.BottomLeft, new(sel.Left, cy)]; }

    /// <summary>The area in whole points, and its size in the video (even numbers).</summary>
    Rect Whole() => new(Math.Round(sel.X), Math.Round(sel.Y), Math.Round(sel.Width), Math.Round(sel.Height));
    PixelSize Pixels() { var r = Whole(); return new((int)(r.Width * display.Scale) / 2 * 2, (int)(r.Height * display.Scale) / 2 * 2); }

    void OnDown(object s, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(canvas).Properties;
        if (props.IsRightButtonPressed) { Cancel(); return; }
        if (!props.IsLeftButtonPressed || toolbar.IsPointerOver) return;
        var p = e.GetPosition(canvas);
        if (e.ClickCount == 2 && Has && sel.Contains(p)) { Confirm(); return; }
        anchor = p; startSel = sel;
        handle = Has ? Array.FindIndex(Handles(), h => Dist(h, p) <= 10) : -1;
        if (handle >= 0) mode = Mode.Resize;
        else if (Has && sel.Contains(p)) mode = Mode.Move;
        else
        {
            mode = Mode.New; sel = new Rect(p, new Size());
            foreach (var o in all) if (o != this && o.Has) { o.sel = default; o.Refresh(); }   // one area on all displays together
        }
        e.Pointer.Capture(canvas);
        Refresh();
    }

    static readonly StandardCursorType[] Arrows = [StandardCursorType.TopLeftCorner, StandardCursorType.SizeNorthSouth, StandardCursorType.TopRightCorner, StandardCursorType.SizeWestEast, StandardCursorType.BottomRightCorner, StandardCursorType.SizeNorthSouth, StandardCursorType.BottomLeftCorner, StandardCursorType.SizeWestEast];

    void OnMove(object s, PointerEventArgs e)
    {
        double W = display.Bounds.Width, H = display.Bounds.Height;
        var q = e.GetPosition(canvas);
        if (mode == Mode.None)
        {
            int i = Has ? Array.FindIndex(Handles(), h => Dist(h, q) <= 10) : -1;
            canvas.Cursor = Overlay.Cursor(i >= 0 ? Arrows[i] : Has && sel.Contains(q) ? StandardCursorType.SizeAll : StandardCursorType.Cross);
            return;
        }
        var p = new Point(Math.Clamp(q.X, 0, W), Math.Clamp(q.Y, 0, H));
        switch (mode)
        {
            case Mode.New: sel = Between(anchor, p); break;
            case Mode.Move:
                sel = new Rect(Math.Clamp(startSel.X + p.X - anchor.X, 0, W - startSel.Width), Math.Clamp(startSel.Y + p.Y - anchor.Y, 0, H - startSel.Height), startSel.Width, startSel.Height); break;
            case Mode.Resize: sel = ResizedTo(startSel, handle, p); break;
        }
        Refresh();
    }

    internal static Rect Between(Point a, Point b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    /// <summary>r with handle 0-7 (clockwise from the top left) dragged to p; the opposite side stays.</summary>
    internal static Rect ResizedTo(Rect r, int handle, Point p)
    {
        double l = r.Left, t = r.Top, rr = r.Right, b = r.Bottom;
        if (handle is 0 or 6 or 7) l = p.X;
        if (handle is 2 or 3 or 4) rr = p.X;
        if (handle is 0 or 1 or 2) t = p.Y;
        if (handle is 4 or 5 or 6) b = p.Y;
        return Between(new Point(l, t), new Point(rr, b));
    }

    void OnUp(object s, PointerReleasedEventArgs e)
    {
        if (mode == Mode.None) return;
        mode = Mode.None; e.Pointer.Capture(null);
        if (sel.Width < 8 || sel.Height < 8) sel = startSel;   // accidental click
        Refresh();
    }

    void OnKey(object s, KeyEventArgs e)
    {
        e.Handled = true;
        if (e.Key == Key.Escape) { Cancel(); return; }
        var w = all.FirstOrDefault(o => o.Has);   // the keys may arrive at another display's window
        if (w == null) { e.Handled = false; return; }
        if (e.Key is Key.Enter or Key.Return) { w.Confirm(); return; }
        double step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1, dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0, dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
        if (dx == 0 && dy == 0) { e.Handled = false; return; }
        double W = w.display.Bounds.Width, H = w.display.Bounds.Height; var r = w.sel;
        w.sel = e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            ? new Rect(r.X, r.Y, Math.Clamp(r.Width + dx, 8, W - r.X), Math.Clamp(r.Height + dy, 8, H - r.Y))
            : new Rect(Math.Clamp(r.X + dx, 0, W - r.Width), Math.Clamp(r.Y + dy, 0, H - r.Height), r.Width, r.Height);
        w.Refresh();
    }

    void Confirm()
    {
        var r = Whole();
        if (r.Width < 16 || r.Height < 16) return;
        Finish(r.Translate(new Vector(display.Bounds.X, display.Bounds.Y)));
    }

    void Cancel() => Finish(null);
    void Finish(Rect? r) { if (!done.TrySetResult(r)) return; foreach (var w in all.ToList()) w.Close(); }

#if LOCAL_TESTS
    internal static List<RegionSelector> Current;
    internal void TestSelect(Rect local) { sel = local; Refresh(); }
    internal void TestConfirm() => Confirm();
    internal Rect Area => sel;
    internal string HintText => ((TextBlock)hint.Child).Text;
#endif

    static List<RegionSelector> open;
    /// <summary>As if Return was pressed; nothing happens while there is no area yet.</summary>
    public static void ConfirmOpen() => open?.FirstOrDefault(w => w.Has)?.Confirm();

    /// <summary>Opens the selector; returns the area if confirmed. record: confirming starts a recording, recordKey is the shortcut for it.</summary>
    public static async Task<Rect?> Pick(Rect? initial, bool record = false, string recordKey = null)
    {
        var back = MacSystem.RememberFront();
        var done = new TaskCompletionSource<Rect?>(); var all = new List<RegionSelector>();
        foreach (var d in MacNative.Displays()) all.Add(new RegionSelector(d, all, done, initial, record, recordKey));
        open = all;
#if LOCAL_TESTS
        Current = all;
#endif
        foreach (var w in all.ToList()) MacNative.Show(w, MacNative.LevelOverlay, shadow: false);
        var r = await done.Task;
        open = null;
        back();
        return r;
    }
}
