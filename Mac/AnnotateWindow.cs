using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Capture;

/// <summary>The frozen picture of one display.</summary>
sealed record ShotImage(MacDisplay Display, Bitmap Picture)
{
    /// <summary>Freezes all displays at the same moment. Throws EngineException.</summary>
    public static async Task<List<ShotImage>> TakeAll()
    {
        var dir = Path.Combine(AppPaths.Cache, "shot"); Directory.CreateDirectory(dir);
        var o = await Engine.Call("shot", new() { ["dir"] = dir, ["cursor"] = false, ["pid"] = Environment.ProcessId }, 20000);
        var displays = MacNative.Displays(); var list = new List<ShotImage>();
        foreach (var i in Engine.List(o, "images"))
        {
            int w = (int)Engine.Number(i, "width"), h = (int)Engine.Number(i, "height"); var file = Engine.Text(i, "file");
            var bytes = await File.ReadAllBytesAsync(file);
            try { File.Delete(file); } catch { }
            if (w <= 0 || h <= 0 || bytes.Length < (long)w * h * 4) throw new EngineException("failed", "Incomplete picture");
            uint id = (uint)Engine.Number(i, "display");
            double pw = Engine.Number(i, "w");
            var d = displays.FirstOrDefault(x => x.Id == id) ?? new MacDisplay(id, list.Count, false, new Rect(Engine.Number(i, "x"), Engine.Number(i, "y"), pw, Engine.Number(i, "h")), w / Math.Max(1, pw));
            list.Add(new ShotImage(d, FromPixels(bytes, w, h)));
        }
        if (list.Count == 0) throw new EngineException("noDisplay", "No picture");
        return list.OrderBy(x => x.Display.Index).ToList();
    }

    public static Bitmap FromPixels(byte[] bgra, int w, int h)
    {
        var pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
        try { return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, pin.AddrOfPinnedObject(), new PixelSize(w, h), new Vector(96, 96), w * 4); }
        finally { pin.Free(); }
    }

    /// <summary>All displays in one picture, arranged as on the desk, in the resolution of the sharpest one.</summary>
    public static Bitmap Together(IReadOnlyList<ShotImage> all)
    {
        var area = all.Select(i => i.Display.Bounds).Aggregate((a, b) => a.Union(b)); double k = all.Max(i => i.Display.Scale);
        var rt = new RenderTargetBitmap(new PixelSize((int)Math.Round(area.Width * k), (int)Math.Round(area.Height * k)));
        using var dc = rt.CreateDrawingContext();
        dc.FillRectangle(Brushes.Black, new Rect(rt.Size));
        foreach (var i in all)
            using (dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = i.Display.Scale == k ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality }))
                dc.DrawImage(i.Picture, new Rect((i.Display.Bounds.X - area.X) * k, (i.Display.Bounds.Y - area.Y) * k, i.Display.Bounds.Width * k, i.Display.Bounds.Height * k));
        return rt;
    }
}

/// <summary>One screenshot: an editor window on every display (a Mac window can't reach over two), closed together.</summary>
sealed class ShotSession
{
    readonly List<ShotImage> images;
    readonly List<AnnotateWindow> windows = new();
    readonly Action back = MacSystem.RememberFront();
    bool closing;
    public event Action Closed;
    public bool Many => images.Count > 1;
    public IReadOnlyList<AnnotateWindow> Windows => windows;

    public ShotSession(List<ShotImage> all) { images = all; foreach (var i in all) Add(new AnnotateWindow(this, i, false)); }
    void Add(AnnotateWindow w) { windows.Add(w); w.Closed += (_, _) => { windows.Remove(w); if (!closing) Close(); }; }

    public void Show()
    {
        foreach (var w in windows.ToList()) MacNative.Show(w, MacNative.LevelOverlay, shadow: false);
        uint here = MacNative.DisplayUnderMouse(images.Select(i => i.Display).ToList()).Id;
        (windows.FirstOrDefault(w => w.Display.Id == here) ?? windows[0]).Activate();
    }

    public void Close()
    {
        if (closing) return;
        closing = true;
        foreach (var w in windows.ToList()) w.Close();
        back();
        foreach (var i in images) i.Picture.Dispose();
        Closed?.Invoke();
    }

    /// <summary>There is one selection on all displays together.</summary>
    public void Only(AnnotateWindow me) { foreach (var w in windows) if (w != me) w.ClearSelection(); }
    public void SetMode(string id) { foreach (var w in windows) w.SetShotMode(id, false); }

    /// <summary>All displays in one picture: shown scaled down on this display, where it can be drawn on.</summary>
    public void SelectAll(AnnotateWindow from)
    {
        if (!Many) { from.SelectWhole(); return; }
        var old = windows.ToList(); var together = new ShotImage(from.Display, ShotImage.Together(images));
        images.Add(together);
        var w = new AnnotateWindow(this, together, true); w.LikeBefore(from);
        closing = true; foreach (var o in old) o.Close(); closing = false;
        windows.Clear(); Add(w);
        MacNative.Show(w, MacNative.LevelOverlay, shadow: false); w.Activate(); w.SelectWhole();
    }
}

/// <summary>
/// One-step screenshot: select an area on the frozen screen and draw on it in place (arrow, line, rectangle, ellipse, pen,
/// highlighter, text, number, pixelate). Ways to select: Area, Freeform (transparent outside the shape) and Full screen.
/// Drawings are moved by dragging them, with any tool (see ShotMath.GripOf); ⌘ switches between moving and drawing.
/// ⌘C / Return: copy and close · ⌘S: save (and copy) and close · Esc: close. Works in picture pixels; the result is the exact
/// pixels of the selection.
/// </summary>
sealed class AnnotateWindow : Window
{
    sealed record Act(Action Undo, Action Redo);
    enum SelMode { None, New, Move, Resize, Rotate }

    public static readonly Color[] Palette =
    [
        Color.FromRgb(0xFF, 0x3B, 0x47), Color.FromRgb(0xFF, 0x9F, 0x1A), Color.FromRgb(0xFF, 0xD6, 0x0A), Color.FromRgb(0x34, 0xC7, 0x59),
        Color.FromRgb(0x0A, 0x84, 0xFF), Color.FromRgb(0x7B, 0x6C, 0xFF), Color.FromRgb(0xFF, 0x4F, 0xA3), Colors.White, Color.FromRgb(0x11, 0x12, 0x15),
    ];

    readonly ShotSession session;
    readonly Bitmap src;
    readonly int pw, ph;
    readonly double k;       // picture pixels per point of this window
    readonly Point off;      // where the picture starts in this window (points)
    readonly bool scaled;    // the picture of all displays, scaled down to fit
    readonly DateTime stamp = DateTime.Now;
    readonly List<Mark> marks = new();
    readonly List<Act> undo = new(), redo = new();
    readonly Dictionary<string, ToggleButton> toolBtns = new(), modeBtns = new();
    readonly List<ToggleButton> swatches = new();
    readonly Surface surface;
    readonly Canvas ui = new();
    readonly Border modeBar, hint, bar, side;
    readonly TextBlock hintText = Ui.Text("", 13, wrap: true), sizeValue = new() { Width = 20, FontFamily = Overlay.Mono, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    readonly Slider sizeSlider = new() { Width = 78, Minimum = 1, Maximum = 24, VerticalAlignment = VerticalAlignment.Center };
    readonly ToggleButton fillBtn;
    public MacDisplay Display { get; }

    string tool = "area", drawTool = "rect", shotMode = "area";
    Color color = Palette[0];
    double size = 4;
    bool fill;

    Rect sel; double angle;                     // unrotated rectangle (pixels), degrees clockwise around its centre
    List<Point> lasso; Geometry lassoGeo;       // freeform outline (null: rectangle)
    SelMode selMode; int handle = -1; Point anchor; Rect startSel; double startAngle; List<Point> startLasso;
    bool pendingClick, drawing, dragging, dragMoved; Point p0; Vector drag0; Point? mouse;
    Mark cur, selected, pendingItem; Rect? preview;
    TextBox editing; Border editBox; Point editAt;

    static Settings S => App.Me?.S;
    /// <summary>The settings, if the user wants the last choices remembered; otherwise null: every screenshot starts fresh (except for the thickness).</summary>
    static Settings Kept => S is { RememberChoices: true } s ? s : null;
    bool HasSel => sel.Width >= 2 && sel.Height >= 2;

    public AnnotateWindow(ShotSession owner, ShotImage image, bool fit)
    {
        session = owner; Display = image.Display; src = image.Picture; scaled = fit;
        pw = src.PixelSize.Width; ph = src.PixelSize.Height;
        var b = Display.Bounds;
        k = fit ? Math.Max(pw / b.Width, ph / b.Height) : pw / b.Width;
        off = fit ? new Point((b.Width - pw / k) / 2, (b.Height - ph / k) / 2) : default;
        Overlay.Setup(this, Loc.T("annot.windowTitle"), activate: true);
        Background = Brushes.Black;
        Overlay.Cover(this, b);

        surface = new Surface(this);
        modeBar = Floating(BuildModes(), 19, new Thickness(3));
        hintText.Foreground = Brushes.White; hintText.TextAlignment = TextAlignment.Center; hintText.MaxWidth = Math.Max(300, b.Width - 120);
        hint = Floating(hintText, 10, new Thickness(16, 10)); hint.IsHitTestVisible = false;
        fillBtn = new ToggleButton { Classes = { "tool" }, Content = new Border { Width = 13, Height = 13, CornerRadius = new CornerRadius(2), Background = Ui.Res("TextDim") } };
        ToolTip.SetTip(fillBtn, Loc.T("annot.fillTip"));
        fillBtn.IsCheckedChanged += (_, _) => { fill = fillBtn.IsChecked == true; StyleEdit(); Restyle(); };
        ToolTip.SetTip(sizeSlider, Loc.T("annot.sizeTip"));
        bar = Floating(Ui.Row(0, BuildTools(), Sep(), BuildSwatches(), Sep(), sizeSlider, new Border { Width = 5 }, sizeValue, fillBtn), 10, new Thickness(5));
        side = Floating(BuildSide(), 10, new Thickness(5));
        ui.Children.AddRange([modeBar, hint, bar, side]);
        Content = new Panel { Children = { surface, ui } };

        if (Kept is { } last)
        {
            if (toolBtns.ContainsKey(last.AnnotTool ?? "") && last.AnnotTool is not ("area" or "select")) drawTool = last.AnnotTool;
            if (last.AnnotColor is >= 0 and < 9) color = Palette[last.AnnotColor];
        }
        if (S is { } all) size = Math.Clamp(all.AnnotSize, 1, 24);   // the thickness is always kept
        sizeSlider.Value = size; sizeValue.Text = size.ToString("0");
        sizeSlider.ValueChanged += (_, e) =>
        {
            size = Math.Round(e.NewValue); sizeValue.Text = size.ToString("0");
            if (S is { } k) { k.AnnotSize = (int)size; k.Save(); }
            StyleEdit(); Restyle();
        };
        foreach (var w in swatches) w.IsChecked = (Color)w.Tag == color;
        SetShotMode(Kept?.ShotMode is "free" or "full" ? Kept.ShotMode : "area", false);
        SelectTool("area");

        surface.PointerPressed += OnDown; surface.PointerMoved += OnMove; surface.PointerReleased += OnUp;
        surface.PointerExited += (_, _) => { mouse = null; if (!HasSel) LayoutUi(); };
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        // ⌘ switches between moving and drawing: show it before the mouse moves
        AddHandler(KeyDownEvent, (_, e) => ModifierChanged(e, true), RoutingStrategies.Tunnel, handledEventsToo: true); AddHandler(KeyUpEvent, (_, e) => ModifierChanged(e, false), RoutingStrategies.Tunnel);
        Opened += (_, _) => LayoutUi();
    }

    // ---------- toolbars ----------

    static Border Floating(Control c, double radius, Thickness pad) => new()
    { Background = Overlay.Brush(0xF2141519), BorderBrush = Overlay.Brush(0x30FFFFFF), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(radius), Padding = pad, Child = c, Cursor = Cursor.Default };
    static Border Sep() => new() { Width = 1, Height = 22, Margin = new Thickness(6, 0), Background = Overlay.Brush(0x33FFFFFF), VerticalAlignment = VerticalAlignment.Center };

    Control BuildTools()
    {
        var row = Ui.Row(0);
        foreach (var (id, tip, icon) in new (string, string, Control)[]
        {
            ("area", "annot.toolArea", new LineIcon("M5,2 L5,13 L16,13 M2,5 L13,5 L13,16")),
            ("select", "annot.toolSelect", new LineIcon("M4,2 L4,15 L7.5,11.5 L10,16.5 L12,15.5 L9.6,10.6 L14,10.6 Z", true)),
            ("arrow", "annot.toolArrow", new LineIcon("M3,15 L14,4 M8,4 L14,4 L14,10")),
            ("line", "annot.toolLine", new LineIcon("M3,15 L15,3")),
            ("rect", "annot.toolRect", new LineIcon("M2.5,4.5 L15.5,4.5 L15.5,13.5 L2.5,13.5 Z")),
            ("ellipse", "annot.toolEllipse", new LineIcon("M2.5,9 A6.5,5 0 1 1 15.5,9 A6.5,5 0 1 1 2.5,9 Z")),
            ("pen", "annot.toolPen", new LineIcon("M3.5,14.5 L4.5,11 L12,3.5 L14.5,6 L7,13.5 Z M10.5,5 L13,7.5")),
            ("marker", "annot.toolMarker", new LineIcon("M3,13 C6,9 9,12 15,5", false, 4.5)),
            ("text", "annot.toolText", new TextBlock { Text = "Aa", FontSize = 14, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }),
            ("step", "annot.toolStep", new LineIcon("M9,2.5 A6.5,6.5 0 1 1 8.99,2.5 Z M7.8,6.5 L9.6,5.6 L9.6,12.4")),
            ("pixel", "annot.toolPixel", new LineIcon("M3,3 h4 v4 h-4 Z M11,3 h4 v4 h-4 Z M7,7 h4 v4 h-4 Z M3,11 h4 v4 h-4 Z M11,11 h4 v4 h-4 Z", true)),
        })
        {
            var b = new ToggleButton { Classes = { "tool" }, Content = icon };
            ToolTip.SetTip(b, Loc.T(tip));
            b.Click += (_, _) => SelectTool(id);
            toolBtns[id] = b; row.Children.Add(b);
            if (id == "select") row.Children.Add(Sep());
        }
        return row;
    }

    Control BuildModes()
    {
        var row = Ui.Row(0);
        foreach (var (id, label, tip, icon) in new (string, string, string, string)[]
        {
            ("area", "annot.modeArea", "annot.modeAreaTip", "M2.5,5 V2.5 H5 M8,2.5 H10 M13,2.5 H15.5 V5 M15.5,8 V10 M15.5,13 V15.5 H13 M10,15.5 H8 M5,15.5 H2.5 V13 M2.5,10 V8"),
            ("free", "annot.modeFree", "annot.modeFreeTip", "M9,3 C14,2.5 16.5,5.5 15.5,8.5 C14.5,11.5 10,12 7,11.5 C3.5,11 1.5,8.5 2.5,6 C3.3,4 5.5,3.2 9,3 Z M6.5,11.5 C5.5,13 6.5,15 8.5,15.5"),
            ("full", "annot.modeFull", session.Many ? "annot.modeFullTipMany" : "annot.modeFullTip", "M2,3 H16 V12.5 H2 Z M6.5,15.5 H11.5 M9,12.5 V15.5"),
        })
        {
            var b = new ToggleButton { Classes = { "mode" }, Content = Ui.Row(6, new LineIcon(icon), new TextBlock { Text = Loc.T(label), VerticalAlignment = VerticalAlignment.Center }) };
            ToolTip.SetTip(b, Loc.T(tip));
            // "Full screen" takes the screen even when it is already the chosen mode
            b.Click += (_, _) => { SetShotMode(id, true); if (id == "full") SelectWhole(); };
            modeBtns[id] = b; row.Children.Add(b);
        }
        return row;
    }

    Control BuildSwatches()
    {
        var row = Ui.Row(0);
        for (int i = 0; i < Palette.Length; i++)
        {
            int idx = i; var c = Palette[i];
            var b = new ToggleButton { Tag = c, Width = 28, Height = 28, Padding = default, Margin = default, CornerRadius = new CornerRadius(14), Classes = { "tool" }, Content = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(c), BorderBrush = Overlay.Brush(0x40FFFFFF), BorderThickness = new Thickness(1) } };
            ToolTip.SetTip(b, Loc.F("annot.color", i + 1));
            b.Click += (_, _) => PickColor(idx);
            swatches.Add(b); row.Children.Add(b);
        }
        return row;
    }

    Control BuildSide()
    {
        static Border H() => new() { Height = 1, Width = 22, Margin = new Thickness(0, 4), Background = Overlay.Brush(0x33FFFFFF) };
        return Ui.Col(0,
            Ui.Button("\uE8C8", null, () => _ = CopyAndClose(), "icon", Loc.T("annot.copyTip")), Ui.Button("\uE74E", null, () => _ = SaveAndClose(), "icon", Loc.T("annot.saveTip"), "AccentHover"),
            Ui.Button("\uE792", null, () => _ = SaveAs(), "icon", Loc.T("annot.saveAsTip")), H(),
            Ui.Button("\uE7A7", null, DoUndo, "icon", Loc.T("annot.undoTip")), Ui.Button("\uE7A6", null, DoRedo, "icon", Loc.T("annot.redoTip")),
            Ui.Button("\uE74D", null, () => { if (selected != null) DeleteSelected(); else ClearAll(); }, "icon", Loc.T("annot.deleteTip")), H(),
            Ui.Button("\uE711", null, session.Close, "icon", Loc.T("annot.closeTip")));
    }

    /// <summary>This window takes the place of another one: the choices made there go on.</summary>
    internal void LikeBefore(AnnotateWindow w)
    {
        drawTool = w.drawTool; sizeSlider.Value = w.size; fillBtn.IsChecked = w.fill; color = w.color;
        foreach (var b in swatches) b.IsChecked = (Color)b.Tag == color;
        SetShotMode(w.shotMode, false);
    }

    /// <summary>How the next selection is made. user: tell the other displays, and keep it if the setting is on.</summary>
    public void SetShotMode(string id, bool user)
    {
        shotMode = id;
        foreach (var (key, b) in modeBtns) b.IsChecked = key == id;
        hintText.Text = Loc.T(id switch { "free" => "annot.hintFree", "full" => session.Many ? "annot.hintFullMany" : "annot.hintFull", _ => "annot.hint" });
        if (user) { if (Kept is { } k && k.ShotMode != id) { k.ShotMode = id; k.Save(); } session.SetMode(id); }
        LayoutUi();
    }

    public void SelectWhole() => SetSelection(new Rect(0, 0, pw, ph));

    void PickColor(int i)
    {
        color = Palette[i];
        for (int n = 0; n < swatches.Count; n++) swatches[n].IsChecked = n == i;
        if (Kept is { } k) { k.AnnotColor = i; k.Save(); }
        StyleEdit(); Restyle();
        if (tool == "area" && HasSel) SelectTool(drawTool);   // picking a colour means the user wants to draw
    }

    void SelectTool(string id)
    {
        CommitText();
        tool = id;
        foreach (var (key, b) in toolBtns) b.IsChecked = key == id;
        if (id is not ("area" or "select")) { drawTool = id; if (Kept is { } k && k.AnnotTool != id) { k.AnnotTool = id; k.Save(); } }
        if (id != "select") Select(null);
        UpdateCursor(null);
        LayoutUi();
    }

    // ---------- selection ----------

    Point Center => sel.Center;
    Point ToLocal(Point p) => angle == 0 ? p : Rot(p, Center, -angle);
    Point ToWorld(Point p) => angle == 0 ? p : Rot(p, Center, angle);
    Geometry LassoGeo => lassoGeo ??= Outline(lasso, 0, 0);
    bool InSel(Point p) => HasSel && (lasso != null ? LassoGeo.FillContains(p) : sel.Contains(ToLocal(p)));

    static Geometry Outline(IReadOnlyList<Point> pts, double dx, double dy)
    {
        var g = new StreamGeometry();
        using var s = g.Open();
        s.SetFillRule(FillRule.NonZero);   // a loop that crosses itself stays filled
        s.BeginFigure(new Point(pts[0].X - dx, pts[0].Y - dy), true);
        for (int i = 1; i < pts.Count; i++) s.LineTo(new Point(pts[i].X - dx, pts[i].Y - dy));
        s.EndFigure(true);
        return g;
    }

    Point[] Corners() => new[] { sel.TopLeft, sel.TopRight, sel.BottomRight, sel.BottomLeft }.Select(ToWorld).ToArray();
    Rect WorldBounds() => angle == 0 ? sel : BoundsOf(Corners().ToList());
    Point[] HandleLocals() { double cx = Center.X, cy = Center.Y; return [sel.TopLeft, new(cx, sel.Top), sel.TopRight, new(sel.Right, cy), sel.BottomRight, new(cx, sel.Bottom), sel.BottomLeft, new(sel.Left, cy)]; }
    Point RotHandleLocal => new(Center.X, sel.Top - 30 * k);

    /// <summary>Pixel box of the output: the selection itself, or its bounding box when rotated or freeform.</summary>
    PixelRect SelPx()
    {
        var b = WorldBounds(); int x, y, r, d;
        if (angle != 0 || lasso != null) (x, y, r, d) = ((int)Math.Floor(b.X), (int)Math.Floor(b.Y), (int)Math.Ceiling(b.Right), (int)Math.Ceiling(b.Bottom));
        else (x, y, r, d) = ((int)Math.Floor(b.X + 0.5), (int)Math.Floor(b.Y + 0.5), (int)Math.Round(b.Right), (int)Math.Round(b.Bottom));
        int x0 = Math.Clamp(x, 0, pw - 1), y0 = Math.Clamp(y, 0, ph - 1);
        return new PixelRect(x0, y0, Math.Clamp(r - x0, 1, pw - x0), Math.Clamp(d - y0, 1, ph - y0));
    }

    /// <summary>0-7 edge/corner handle, 8 rotation handle, -1 none.</summary>
    int HandleAt(Point p)
    {
        if (!HasSel || lasso != null) return -1;
        double tol = 9 * k;
        if (Dist(ToWorld(RotHandleLocal), p) <= tol + 2) return 8;
        return Array.FindIndex(HandleLocals(), h => Dist(ToWorld(h), p) <= tol);
    }

    /// <summary>On the selection border (to grab and move it with any tool)?</summary>
    bool OnBorder(Point p)
    {
        if (!HasSel) return false;
        if (lasso != null) return LassoGeo.StrokeContains(new Pen(Brushes.Black, 14 * k), p);
        var l = ToLocal(p); double b = 7 * k;
        return sel.Inflate(b).Contains(l) && !(sel.Width > 2 * b && sel.Height > 2 * b && sel.Deflate(b).Contains(l));
    }

    void UpdateCursor(Point? at, bool turned = false)
    {
        var c = tool switch { "select" => StandardCursorType.Arrow, "text" => StandardCursorType.Ibeam, _ => StandardCursorType.Cross };
        if (at is { } q)
        {
            int h = HandleAt(q);
            if (h == 8) c = StandardCursorType.Hand;
            else if (h >= 0)
            {
                // nearest resize cursor for the current rotation
                int idx = (int)Math.Round((((h is 0 or 4 ? 45 : h is 2 or 6 ? 135 : h is 1 or 5 ? 90 : 0) + angle) % 180 + 180) % 180 / 45.0) % 4;
                c = idx switch { 0 => StandardCursorType.SizeWestEast, 1 => StandardCursorType.TopLeftCorner, 2 => StandardCursorType.SizeNorthSouth, _ => StandardCursorType.TopRightCorner };
            }
            else if (OnBorder(q) || tool == "area" && InSel(q) || HasSel && Grab(q, turned) != null) c = StandardCursorType.SizeAll;
        }
        surface.Cursor = Overlay.Cursor(CursorNow = c);
    }
    internal StandardCursorType CursorNow { get; private set; }

    /// <summary>The drawing that a press at p takes hold of, null: a press there draws (or moves the area). turned: with ⌘ it is the other way round.</summary>
    Mark Grab(Point p, bool turned)
    {
        var m = Mark.Under(marks, p, tool);
        if (!turned || tool is "area" or "select") return m;
        return m != null ? null : Mark.Under(marks, p, "select");
    }

    void ModifierChanged(KeyEventArgs e, bool down)
    {
        bool key = OperatingSystem.IsMacOS() ? e.Key is Key.LWin or Key.RWin : e.Key is Key.LeftCtrl or Key.RightCtrl;
        if (key && mouse is { } p && !drawing && !dragging && !pendingClick && selMode == SelMode.None) UpdateCursor(p, down);
    }

    public void SetSelection(Rect px)
    {
        sel = px.Intersect(new Rect(0, 0, pw, ph)); angle = 0; lasso = null; lassoGeo = null;
        session.Only(this);
        if (tool == "area" && HasSel) SelectTool(drawTool);
        LayoutUi();
    }

    /// <summary>The selection moved to another display.</summary>
    public void ClearSelection()
    {
        CommitText();
        if (!HasSel && tool == "area") return;
        sel = default; angle = 0; lasso = null; lassoGeo = null; selMode = SelMode.None;
        SelectTool("area");
    }

    public void SetRotation(double deg)
    {
        if (lasso != null) return;   // a freeform shape is not rotated
        angle = Math.Round(((deg % 360) + 540) % 360 - 180, 1);
        if (Math.Abs(angle) < 0.05) angle = 0;
        LayoutUi();
    }

    // ---------- mouse ----------

    Point Px(PointerEventArgs e) { var p = e.GetPosition(surface); return new Point((p.X - off.X) * k, (p.Y - off.Y) * k); }
    Point ClampFull(Point p) => new(Math.Clamp(p.X, 0, pw), Math.Clamp(p.Y, 0, ph));
    Point ClampSel(Point p)
    {
        if (!HasSel) return ClampFull(p);
        var b = WorldBounds();
        return new(Math.Clamp(p.X, Math.Max(0, b.Left), Math.Min(pw, b.Right)), Math.Clamp(p.Y, Math.Max(0, b.Top), Math.Min(ph, b.Bottom)));
    }

    void BeginSel(SelMode m, Point raw) { selMode = m; anchor = raw; startSel = sel; startAngle = angle; startLasso = lasso?.ToList(); LayoutUi(); }

    void OnDown(object s, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(surface).Properties;
        if (props.IsRightButtonPressed)
        {
            // right click: deselect the selected drawing; close if there are no drawings
            if (selected != null) Select(null); else if (undo.Count == 0) session.Close();
            return;
        }
        if (!props.IsLeftButtonPressed) return;
        var raw = Px(e); bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (editing != null) { CommitText(); if (tool == "text") return; }
        e.Pointer.Capture(surface);

        // handles and the border work with every tool: resize / rotate / move
        int hidx = HandleAt(raw);
        if (hidx == 8) { BeginSel(SelMode.Rotate, raw); return; }
        if (hidx >= 0) { handle = hidx; BeginSel(SelMode.Resize, raw); return; }
        if (OnBorder(raw)) { BeginSel(SelMode.Move, raw); return; }

        if (!HasSel || tool == "area")
        {
            if (InSel(raw)) { if (e.ClickCount == 2) { _ = CopyAndClose(); return; } BeginSel(SelMode.Move, raw); }
            else if (shotMode == "full") { if (shift) session.SelectAll(this); else SelectWhole(); }
            else
            {
                var c0 = ClampFull(raw);
                angle = 0; lasso = shotMode == "free" ? [c0] : null; lassoGeo = null; sel = new Rect(c0, new Size());
                session.Only(this);
                BeginSel(SelMode.New, c0);
            }
            return;
        }
        var hit = Grab(raw, Ui.Cmd(e.KeyModifiers));
        bool clickAdds = tool is "text" or "step" && InSel(raw);
        if (hit != null && !clickAdds) { BeginDrag(hit, raw); return; }
        Select(null);                  // a colour picked from now on is for the next drawing
        if (!InSel(raw)) return;       // drawing only inside the area
        var p = ClampSel(raw);
        if (tool == "select") { BeginSel(SelMode.Move, raw); return; }   // drag from an empty spot: move the area
        if (clickAdds) { pendingClick = true; pendingItem = hit; anchor = raw; p0 = p; return; }   // click adds; press and drag moves the drawing under the mouse or the area

        drawing = true; p0 = p;
        cur = tool switch
        {
            "pen" or "marker" => new StrokeMark { Marker = tool == "marker", Points = { p } },
            "line" or "arrow" => new LineMark { Arrow = tool == "arrow", A = p, B = p },
            "rect" or "ellipse" => new BoxMark { Ellipse = tool == "ellipse", Area = new Rect(p, new Size()) },
            _ => null,   // pixelate: only a preview while dragging
        };
        if (cur != null) { cur.K = k; cur.Restyle(color, size, fill); }
        if (cur == null) preview = new Rect(p, new Size());
        surface.InvalidateVisual();
    }

    void BeginDrag(Mark m, Point raw) { Select(m); dragging = true; dragMoved = false; anchor = raw; drag0 = m.Offset; }

    void OnMove(object s, PointerEventArgs e)
    {
        var raw = Px(e); bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift); mouse = raw;
        if (pendingClick)
        {
            if (Dist(raw, anchor) <= 5 * k) return;
            pendingClick = false;
            if (pendingItem != null) { BeginDrag(pendingItem, anchor); pendingItem = null; } else { Select(null); BeginSel(SelMode.Move, anchor); }
        }
        if (selMode != SelMode.None) { MoveSel(raw, shift); LayoutUi(); return; }
        if (dragging && selected != null)
        {
            if (!dragMoved && Dist(raw, anchor) < 3 * k) return;   // a click only selects
            dragMoved = true;
            var to = ClampFull(raw);   // the grabbed point stays on the picture, so a drawing can't get lost
            selected.Offset = new Vector(drag0.X + to.X - anchor.X, drag0.Y + to.Y - anchor.Y); surface.InvalidateVisual(); return;
        }
        if (!drawing) { UpdateCursor(raw, Ui.Cmd(e.KeyModifiers)); return; }
        var q = ClampSel(raw);
        switch (cur)
        {
            case null: preview = RegionSelector.Between(p0, q); break;
            case StrokeMark m: if (Dist(m.Points[^1], q) >= 1) m.Points.Add(q); break;
            case LineMark l: l.B = shift ? Snap45(p0, q) : q; break;
            case BoxMark b:
                var r = RegionSelector.Between(p0, q);
                if (shift) { double d = Math.Max(r.Width, r.Height); r = new Rect(q.X < p0.X ? p0.X - d : p0.X, q.Y < p0.Y ? p0.Y - d : p0.Y, d, d); }
                b.Area = r; break;
        }
        surface.InvalidateVisual();
    }

    void MoveSel(Point raw, bool shift)
    {
        var p = ClampFull(raw);
        switch (selMode)
        {
            case SelMode.New:
                if (lasso == null) { sel = RegionSelector.Between(anchor, p); break; }
                if (Dist(p, lasso[^1]) < 1.5 * k) return;
                lasso.Add(p); lassoGeo = null; sel = BoundsOf(lasso);
                break;
            case SelMode.Move:
                double dx = raw.X - anchor.X, dy = raw.Y - anchor.Y;
                if (angle == 0) { dx = Math.Clamp(startSel.X + dx, 0, pw - startSel.Width) - startSel.X; dy = Math.Clamp(startSel.Y + dy, 0, ph - startSel.Height) - startSel.Y; }
                else { var c = startSel.Center; dx = Math.Clamp(c.X + dx, 0, pw) - c.X; dy = Math.Clamp(c.Y + dy, 0, ph) - c.Y; }   // when rotated, keep the centre on screen
                sel = startSel.Translate(new Vector(dx, dy));
                if (startLasso != null) { lasso = startLasso.Select(q => new Point(q.X + dx, q.Y + dy)).ToList(); lassoGeo = null; }
                break;
            case SelMode.Resize:
            {
                // in the rotated frame: the opposite edge stays fixed
                var c0 = startSel.Center;
                var nl = RegionSelector.ResizedTo(startSel, handle, Rot(raw, c0, -startAngle));
                var nc = Rot(nl.Center, c0, startAngle);
                sel = new Rect(nc.X - nl.Width / 2, nc.Y - nl.Height / 2, nl.Width, nl.Height);
                break;
            }
            case SelMode.Rotate:
            {
                var c0 = Center;
                double a = startAngle + (Math.Atan2(raw.Y - c0.Y, raw.X - c0.X) - Math.Atan2(anchor.Y - c0.Y, anchor.X - c0.X)) * 180 / Math.PI;
                if (shift) a = Math.Round(a / 15) * 15; else foreach (double snap in new double[] { 0, 90, -90, 180, -180 }) if (Math.Abs(a - snap) < 2) a = snap;
                SetRotation(a);
                break;
            }
        }
    }

    void OnUp(object s, PointerReleasedEventArgs e)
    {
        e.Pointer.Capture(null);
        if (pendingClick) { pendingClick = false; pendingItem = null; if (tool == "text") StartText(p0); else Add(new StepMark { At = p0, Number = marks.OfType<StepMark>().Count() + 1 }); return; }
        if (selMode != SelMode.None)
        {
            var m = selMode; selMode = SelMode.None; handle = -1;
            if (m == SelMode.New && lasso != null) { if (lasso.Count < 3) sel = default; else { lasso = CleanLasso(lasso, k); sel = BoundsOf(lasso); } }
            if (sel.Width < 4 || sel.Height < 4)
            {
                sel = m == SelMode.New ? default : startSel; lasso = m == SelMode.New ? null : startLasso;
                if (m != SelMode.New) angle = startAngle;
            }
            lassoGeo = null;
            // after the first selection, switch straight to drawing
            if (m == SelMode.New && HasSel && tool == "area") SelectTool(drawTool);
            LayoutUi();
            return;
        }
        if (dragging)
        {
            dragging = false;
            if (selected == null || !dragMoved) return;
            var el = selected; Vector from = drag0, to = el.Offset;
            if (Math.Abs(to.X - from.X) + Math.Abs(to.Y - from.Y) > 0.5) Push(new Act(() => el.Offset = from, () => el.Offset = to));
            // moved on the way with a drawing tool: let go of it, so the next colour is for the next drawing
            if (tool != "select") Select(null);
            UpdateCursor(Px(e), Ui.Cmd(e.KeyModifiers));
            return;
        }
        if (!drawing) return;
        drawing = false;
        var done = cur; cur = null; var pr = preview; preview = null;
        if (pr is { } r) { if (r.Width >= 4 && r.Height >= 4) Add(new PixelMark(src, r, size, k)); }
        else if (done is StrokeMark || done.Bounds.Width >= (3 + size) * k || done.Bounds.Height >= (3 + size) * k) Add(done);
        surface.InvalidateVisual();
    }

    // ---------- text ----------

    void StartText(Point p)
    {
        editAt = new Point(p.X, p.Y - Mark.FontSizeFor(size) * k * 0.65);
        editing = new TextBox { Classes = { "type" }, AcceptsReturn = true, MinWidth = 60 };
        editBox = new Border { Child = editing, CornerRadius = new CornerRadius(3) };
        StyleEdit();
        Canvas.SetLeft(editBox, editAt.X / k + off.X); Canvas.SetTop(editBox, editAt.Y / k + off.Y);
        editing.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Return && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { CommitText(); e.Handled = true; }
            else if (e.Key == Key.Escape) { EndEdit(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        editing.LostFocus += (_, _) => Dispatcher.UIThread.Post(CommitText);
        ui.Children.Add(editBox);
        editing.Focus();
    }

    void StyleEdit()
    {
        if (editing == null) return;
        editing.FontSize = Mark.FontSizeFor(size);
        editing.Foreground = editing.CaretBrush = new SolidColorBrush(fill ? Mark.Contrast(color) : color);
        editBox.Background = fill ? new SolidColorBrush(color) : Overlay.Brush(0x30000000);
    }

    string EndEdit() { var t = editing?.Text; editing = null; if (editBox != null) ui.Children.Remove(editBox); editBox = null; Focus(); return t; }

    void CommitText()
    {
        if (editing == null) return;
        var at = editAt; var text = EndEdit()?.TrimEnd();
        if (!string.IsNullOrWhiteSpace(text)) Add(new TextMark { At = at, Value = text });
    }

    // ---------- drawings ----------

    void Add(Mark m)
    {
        m.K = k; m.Restyle(color, size, fill);
        marks.Add(m);
        Push(new Act(() => { marks.Remove(m); if (selected == m) selected = null; }, () => marks.Add(m)));
        surface.InvalidateVisual();
    }

    void Push(Act a) { undo.Add(a); redo.Clear(); }
    void Select(Mark m) { selected = m; surface?.InvalidateVisual(); }
    void Restyle() { selected?.Restyle(color, size, fill); surface?.InvalidateVisual(); }

    void DeleteSelected()
    {
        if (selected == null) return;
        var m = selected; int i = marks.IndexOf(m); marks.Remove(m); Select(null);
        Push(new Act(() => marks.Insert(Math.Min(i, marks.Count), m), () => marks.Remove(m)));
    }

    void ClearAll()
    {
        if (marks.Count == 0) return;
        var all = marks.ToList(); marks.Clear(); Select(null);
        Push(new Act(() => marks.AddRange(all), () => marks.Clear()));
    }

    void DoUndo() { CommitText(); if (undo.Count == 0) return; var a = undo[^1]; undo.RemoveAt(undo.Count - 1); a.Undo(); redo.Add(a); surface.InvalidateVisual(); }
    void DoRedo() { if (redo.Count == 0) return; var a = redo[^1]; redo.RemoveAt(redo.Count - 1); a.Redo(); undo.Add(a); surface.InvalidateVisual(); }

    // ---------- output ----------

    /// <summary>The selected area with its drawings, pixel for pixel. solid: white instead of transparent outside the shape (JPEG).</summary>
    public RenderTargetBitmap RenderSelection(bool solid = false)
    {
        CommitText();
        var r = SelPx();
        var rt = new RenderTargetBitmap(new PixelSize(r.Width, r.Height));
        using var dc = rt.CreateDrawingContext();
        if (solid) dc.FillRectangle(Brushes.White, new Rect(rt.Size));
        var shape = lasso != null ? Outline(lasso, r.X, r.Y) : angle != 0 ? Outline(Corners(), r.X, r.Y) : null;
        using (shape != null ? dc.PushGeometryClip(shape) : dc.PushClip(new Rect(rt.Size)))
        using (dc.PushTransform(Matrix.CreateTranslation(-r.X, -r.Y)))
        {
            using (dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None })) dc.DrawImage(src, new Rect(0, 0, pw, ph));
            foreach (var m in marks) m.Render(dc);
        }
        return rt;
    }

    public void SaveImage(string path)
    {
        bool jpg = Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg";
        using var bmp = RenderSelection(jpg);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        if (jpg) bmp.Save(path, new JpegBitmapEncoderOptions { Quality = 92 }); else bmp.Save(path, new PngBitmapEncoderOptions());
    }

    async Task<bool> Copy(Bitmap bmp)
    {
        try { return await Files.CopyPicture(bmp, Clipboard); }
        catch (Exception e) { Log.Write("Clipboard: " + e.Message); return false; }
    }

    string DefaultName => Loc.F("file.screenshot", stamp.ToString("yyyy-MM-dd HH-mm-ss"));

    async Task CopyAndClose()
    {
        if (!HasSel) return;
        var bmp = RenderSelection();
        bool ok = await Copy(bmp);
        session.Close();
        ShotToast.Screenshot(bmp, null, ok);
    }

    /// <summary>Saves a PNG into the recordings folder, copies it as well and closes.</summary>
    public async Task<string> SaveAndClose()
    {
        if (!HasSel) return null;
        var path = Exporter.UniquePath(S?.OutputDir ?? Settings.DefaultOutputDir, DefaultName, ".png");
        try { SaveImage(path); } catch (Exception ex) { await Dialog.Show(this, Loc.T("review.saveFailed"), ex.Message); return null; }
        var bmp = RenderSelection();
        bool copied = await Copy(bmp);
        Log.Write("Screenshot saved: " + path);
        session.Close();
        ShotToast.Screenshot(bmp, path, copied);
        return path;
    }

    async Task SaveAs()
    {
        if (!HasSel) return;
        CommitText();
        // the system's save panel must come above this window
        MacNative.Float(this, 0, shadow: false); Topmost = false;
        var dir = S?.OutputDir ?? Settings.DefaultOutputDir; string path;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.T("annot.saveAs"), SuggestedFileName = DefaultName, DefaultExtension = "png",
                SuggestedStartLocation = Directory.Exists(dir) ? await StorageProvider.TryGetFolderFromPathAsync(dir) : null,
                FileTypeChoices = [new FilePickerFileType("PNG") { Patterns = ["*.png"], AppleUniformTypeIdentifiers = ["public.png"] }, new FilePickerFileType("JPEG") { Patterns = ["*.jpg"], AppleUniformTypeIdentifiers = ["public.jpeg"] }],
            });
            path = file?.TryGetLocalPath();
        }
        finally { Topmost = true; MacNative.Float(this, MacNative.LevelOverlay, shadow: false); }
        if (path == null) return;
        try { SaveImage(path); } catch (Exception ex) { await Dialog.Show(this, Loc.T("review.saveFailed"), ex.Message); return; }
        var bmp = RenderSelection();
        session.Close();
        ShotToast.Screenshot(bmp, path, false);
    }

    // ---------- keyboard ----------

    void OnKey(object s, KeyEventArgs e)
    {
        if (editing is { IsFocused: true }) return;
        bool cmd = Ui.Cmd(e.KeyModifiers), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        e.Handled = true;
        if (dragging)
        {
            // Esc puts the drawing back; nothing else happens in the middle of a move
            if (e.Key == Key.Escape && selected != null) { selected.Offset = drag0; dragging = false; if (tool != "select") Select(null); surface.InvalidateVisual(); }
            return;
        }
        // before anything is selected: 1 / 2 / 3 = Area / Freeform / Full screen, F = full screen right away
        if (!cmd && !HasSel && selMode == SelMode.None && tool == "area")
        {
            string mk = e.Key switch { Key.D1 or Key.NumPad1 => "area", Key.D2 or Key.NumPad2 => "free", Key.D3 or Key.NumPad3 or Key.F => "full", _ => null };
            if (mk != null) { SetShotMode(mk, true); if (mk == "full") { if (shift) session.SelectAll(this); else SelectWhole(); } return; }
        }
        switch (e.Key)
        {
            case Key.C when cmd: _ = CopyAndClose(); break;
            case Key.S when cmd && shift: _ = SaveAs(); break;
            case Key.S when cmd: _ = SaveAndClose(); break;
            case Key.A when cmd: SelectWhole(); break;
            case Key.W when cmd: session.Close(); break;
            case Key.Z when cmd && shift: DoRedo(); break;
            case Key.Z when cmd: DoUndo(); break;
            case Key.Enter: _ = CopyAndClose(); break;
            case Key.PageUp or Key.OemOpenBrackets when !cmd: if (HasSel) SetRotation(angle - (shift ? 15 : 1)); break;
            case Key.PageDown or Key.OemCloseBrackets when !cmd: if (HasSel) SetRotation(angle + (shift ? 15 : 1)); break;
            case Key.D0 or Key.NumPad0 when !cmd: if (HasSel) SetRotation(0); break;
            case Key.Delete or Key.Back: DeleteSelected(); break;
            case Key.Escape: if (selected != null) Select(null); else session.Close(); break;
            case Key.C when !cmd: SelectTool("area"); break;
            case Key.V when !cmd: SelectTool("select"); break;
            case Key.A when !cmd: SelectTool("arrow"); break;
            case Key.L when !cmd: SelectTool("line"); break;
            case Key.R when !cmd: SelectTool("rect"); break;
            case Key.E when !cmd: SelectTool("ellipse"); break;
            case Key.P when !cmd: SelectTool("pen"); break;
            case Key.M when !cmd: SelectTool("marker"); break;
            case Key.T when !cmd: SelectTool("text"); break;
            case Key.N when !cmd: SelectTool("step"); break;
            case Key.B when !cmd: SelectTool("pixel"); break;
            case Key.F when !cmd: fillBtn.IsChecked = !fill; break;
            case >= Key.D1 and <= Key.D9 when !cmd: PickColor(e.Key - Key.D1); break;
            case Key.OemPlus or Key.Add: sizeSlider.Value = Math.Min(24, size + 1); break;
            case Key.OemMinus or Key.Subtract: sizeSlider.Value = Math.Max(1, size - 1); break;
            default: e.Handled = false; break;
        }
    }

    // ---------- layout and drawing ----------

    Rect ToDip(Rect px) => new(px.X / k + off.X, px.Y / k + off.Y, px.Width / k, px.Height / k);

    void LayoutUi()
    {
        if (surface == null) return;
        surface.InvalidateVisual();
        double W = Display.Bounds.Width, H = Display.Bounds.Height;
        bool has = HasSel, settled = selMode != SelMode.New;
        bar.IsVisible = side.IsVisible = has && settled;
        modeBar.IsVisible = tool == "area" && settled;
        hint.IsVisible = !has && lasso == null;
        static Size Measure(Control c) { c.Measure(Avalonia.Size.Infinity); return c.DesiredSize; }
        static void At(Control c, double x, double y) { Canvas.SetLeft(c, x); Canvas.SetTop(c, y); }
        double y = 48;   // below the menu bar and the notch
        if (modeBar.IsVisible) { var m = Measure(modeBar); At(modeBar, (W - m.Width) / 2, y); y += m.Height + 8; }
        if (hint.IsVisible) At(hint, (W - Measure(hint).Width) / 2, y);
        if (!bar.IsVisible) return;
        var s = ToDip(WorldBounds()); Size b = Measure(bar), d = Measure(side);
        double L = 4, T = 4, R = W - 4, B = H - 4;
        double bx = Math.Clamp(s.Right - b.Width, L, Math.Max(L, R - b.Width)), by = s.Bottom + 8;
        if (by + b.Height > B) by = s.Top - b.Height - 8;
        if (by < T) by = Math.Max(T, s.Bottom - b.Height - 8);
        double sx = s.Right + 8;
        if (sx + d.Width > R) sx = s.Left - d.Width - 8;
        if (sx < L) sx = Math.Max(L, s.Right - d.Width - 8);
        At(bar, bx, by); At(side, sx, Math.Clamp(s.Top, T, Math.Max(T, B - d.Height)));
        // a selection over the whole screen has both bars inside: keep them apart
        if (new Rect(bx, by, b.Width, b.Height).Intersects(new Rect(sx, Canvas.GetTop(side), d.Width, d.Height))) At(side, sx, Math.Max(T, by - d.Height - 8));
    }

    /// <summary>The frozen picture, the drawings, the dimming and the selection with its handles.</summary>
    sealed class Surface(AnnotateWindow w) : Control
    {
        public override void Render(DrawingContext dc)
        {
            double k = w.k; var whole = new Rect(0, 0, w.pw, w.ph);
            dc.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
            using var scale = dc.PushTransform(Matrix.CreateScale(1 / k, 1 / k) * Matrix.CreateTranslation(w.off));
            using (dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = w.scaled ? BitmapInterpolationMode.MediumQuality : BitmapInterpolationMode.None })) dc.DrawImage(w.src, whole);
            foreach (var m in w.marks) m.Render(dc);
            w.cur?.Render(dc);

            bool has = w.HasSel, free = w.lasso is { Count: >= 3 };
            var hole = free ? w.LassoGeo : has && w.lasso == null ? Outline(w.Corners(), 0, 0) : null;
            Geometry screen = new RectangleGeometry(whole);
            dc.DrawGeometry(Overlay.Brush(0x8C05060A), null, hole == null ? screen : new CombinedGeometry(GeometryCombineMode.Exclude, screen, hole));

            var accent = Ui.Res("Accent"); var dash = new Pen(Brushes.White, 1.5 * k, new DashStyle([4, 3], 0));
            if (w.lasso is { Count: >= 2 })
            {
                var pen = new Pen(accent, 1.5 * k, null, PenLineCap.Round, PenLineJoin.Round);
                if (w.selMode == SelMode.New) for (int i = 1; i < w.lasso.Count; i++) dc.DrawLine(pen, w.lasso[i - 1], w.lasso[i]);   // still open
                else dc.DrawGeometry(null, pen, w.LassoGeo);
            }
            if (has)
            {
                double tagTop = w.WorldBounds().Top;
                if (w.lasso == null)
                {
                    dc.DrawGeometry(null, new Pen(accent, 1.5 * k), hole);
                    var hl = w.HandleLocals(); Point top = w.ToWorld(hl[1]), rh = w.ToWorld(w.RotHandleLocal);
                    dc.DrawLine(new Pen(Brushes.White, 1.2 * k), top, rh);
                    dc.DrawEllipse(Brushes.White, new Pen(accent, 1.5 * k), rh, 5.5 * k, 5.5 * k);
                    foreach (var h in hl)
                    {
                        var c = w.ToWorld(h); double hs = 8 * k;
                        using (dc.PushTransform(Matrix.CreateRotation(w.angle * Math.PI / 180) * Matrix.CreateTranslation(c.X, c.Y))) dc.DrawRectangle(Brushes.White, new Pen(accent, 1.2 * k), new Rect(-hs / 2, -hs / 2, hs, hs), 2 * k, 2 * k);
                    }
                    tagTop = Math.Min(tagTop, rh.Y - 6 * k);
                }
                var r = w.SelPx();
                var text = w.angle == 0 ? $"{r.Width} × {r.Height}" : $"{Math.Round(w.sel.Width)} × {Math.Round(w.sel.Height)}  ·  {w.angle:0.#}°";
                var t = new FormattedText(text, Loc.Culture, FlowDirection.LeftToRight, new Typeface(Overlay.Mono), 12 * k, Brushes.White);
                double tw = t.Width + 12 * k, th = t.Height + 4 * k, ty = tagTop - th - 6 * k;
                if (ty < 2) ty = w.WorldBounds().Top + 6 * k;
                double tx = Math.Clamp(w.WorldBounds().Left, 2, Math.Max(2, w.pw - tw - 2));
                dc.DrawRectangle(Overlay.Brush(0xE615171C), null, new Rect(tx, ty, tw, th), 5 * k, 5 * k);
                dc.DrawText(t, new Point(tx + 6 * k, ty + 2 * k));
            }
            if (w.preview is { } pv) dc.DrawRectangle(Overlay.Brush(0x30000000), dash, pv);
            if (w.selected != null) dc.DrawRectangle(null, new Pen(Brushes.White, k, new DashStyle([4, 3], 0)), w.selected.Bounds.Inflate(4 * k));
        }
    }

#if LOCAL_TESTS
    internal (int w, int h) PictureSize => (pw, ph);
    internal bool Selected => HasSel;
    internal bool FreeSelection => lasso != null;
    internal string Tool => tool;
    internal int Drawings => marks.Count;
    internal IReadOnlyList<Mark> Marks => marks;
    internal Mark Chosen => selected;
    internal string Mode => shotMode;
    internal (string tool, double size, Color color) Choices => (drawTool, size, color);
    internal Rect Area => sel;
    internal TextBox Editing => editing;
    /// <summary>Picture pixels → window points, for simulated mouse input.</summary>
    internal Point Dip(double x, double y) => new(x / k + off.X, y / k + off.Y);
#endif
}
