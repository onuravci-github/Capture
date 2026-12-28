using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace Capture;

/// <summary>
/// One-step screenshot: select an area on the frozen screen and draw on it in place
/// (arrow, line, rectangle, ellipse, pen, highlighter, text, number, pixelate).
/// Ways to select (the pill at the top, 1/2/3, F): Area (rectangle), Freeform (lasso: output is the shape's bounding box,
/// transparent outside the shape) and Full screen (one click takes the screen; Shift: all screens).
/// Drawings are moved by dragging them, with any tool (see ShotMath.GripOf); Ctrl switches between moving and drawing.
/// Ctrl+C / Enter: copy and close · Ctrl+S: save (+clipboard) and close · Esc: close.
/// The drawing canvas uses physical pixels; the output is the exact pixels of the selected area.
/// </summary>
public partial class AnnotateWindow : Window
{
    sealed record Act(Action Undo, Action Redo);

    readonly BitmapSource src;
    readonly int pw, ph;
    readonly Native.RECT virt;
    readonly Image baseImg;
    readonly DateTime stamp = DateTime.Now;
    readonly List<Act> undo = new(), redo = new();
    readonly Dictionary<string, RadioButton> toolBtns = new();
    readonly List<Native.MonitorInfo> mons = Native.ListMonitors();
    double dpi = 1;
    string tool = "area";
    string drawTool = "rect";
    Color color = Color.FromRgb(0xFF, 0x3B, 0x47);
    double size = 4;
    bool fill;

    // Selection (pixels)
    Rect sel = Rect.Empty;          // unrotated rectangle (pixels); rotation center = its middle
    double angle;                   // degrees, clockwise
    double startAngle;
    bool pendingClick;              // number/text: not yet known whether this is a click or a drag
    enum SelMode { None, New, Move, Resize, Rotate }
    SelMode selMode;
    int handle = -1;
    Point anchor;
    Rect startSel;
    // Capture mode for new selections: "area" (rectangle), "free" (lasso), "full" (a whole screen)
    string shotMode = "area";
    readonly Dictionary<string, RadioButton> modeBtns = new();
    List<Point> lasso;              // freeform outline in pixels (null: rectangle selection)
    List<Point> startLasso;
    Geometry lassoGeo;              // closed outline, cached
    Native.MonitorInfo topMon;      // screen the mode pill and the hint are on
    internal bool PinTop;           // tests: keep the pill on topMon instead of following the mouse
    static readonly Brush DimBrush = Solid(Color.FromArgb(0x8C, 0x05, 0x06, 0x0A));
    readonly Path dim = new() { Fill = DimBrush };
    readonly Polygon selLine = new();
    // freeform: the live stroke while drawing, then only the outer edge of the finished shape (no inner lines)
    readonly Path lassoLine = new() { StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    Geometry lassoOutline, lassoOutlineOf;
    readonly Line rotStem = new() { Stroke = Brushes.White };
    readonly Ellipse rotHandle = new() { Fill = Brushes.White, Cursor = Cursors.Hand };
    readonly Rectangle[] handles = new Rectangle[8];
    readonly TextBlock sizeText = new() { Foreground = Brushes.White, FontFamily = new FontFamily("Consolas") };
    readonly Border sizeTag;

    // Drawing state
    bool drawing;
    Point p0;
    FrameworkElement cur;
    FrameworkElement selected;
    bool dragging, dragMoved;
    FrameworkElement pendingItem;   // number/text pressed on a drawing: a click adds, a drag moves the drawing
    Point dragStart;
    double dragX0, dragY0;
    readonly Rectangle selBox = new() { Stroke = Brushes.White, StrokeDashArray = new DoubleCollection { 4, 3 }, Visibility = Visibility.Collapsed };
    readonly Rectangle preview = new() { Stroke = Brushes.White, StrokeDashArray = new DoubleCollection { 4, 3 }, Visibility = Visibility.Collapsed, Fill = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)) };
    TextBox editing;

    public bool NoConfirm; // kept for compatibility (no confirmation is asked anymore)

    public static readonly Color[] Palette =
    {
        Color.FromRgb(0xFF, 0x3B, 0x47), Color.FromRgb(0xFF, 0x9F, 0x1A), Color.FromRgb(0xFF, 0xD6, 0x0A), Color.FromRgb(0x34, 0xC7, 0x59),
        Color.FromRgb(0x0A, 0x84, 0xFF), Color.FromRgb(0x7B, 0x6C, 0xFF), Color.FromRgb(0xFF, 0x4F, 0xA3), Colors.White, Color.FromRgb(0x11, 0x12, 0x15),
    };

    /// <param name="frozen">Frozen image of the whole virtual screen (physical pixels).</param>
    public AnnotateWindow(BitmapSource frozen)
    {
        InitializeComponent();
        src = frozen; pw = frozen.PixelWidth; ph = frozen.PixelHeight;
        virt = Native.VirtualScreen();
        Icon = AppIcon.Window;

        Ink.Width = Over.Width = pw; Ink.Height = Over.Height = ph;
        baseImg = new Image { Source = src, Width = pw, Height = ph, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(baseImg, BitmapScalingMode.NearestNeighbor);
        Ink.Children.Add(baseImg);

        var accent = (Brush)FindResource("Accent");
        selLine.Stroke = accent;
        Over.Children.Add(dim);
        Over.Children.Add(selLine);
        lassoLine.Stroke = accent;
        Over.Children.Add(lassoLine);
        for (int i = 0; i < 8; i++) { handles[i] = new Rectangle { Fill = Brushes.White, Stroke = accent }; Over.Children.Add(handles[i]); }
        rotHandle.Stroke = accent; Over.Children.Add(rotStem); Over.Children.Add(rotHandle);
        sizeTag = new Border { Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x15, 0x17, 0x1C)), Child = sizeText };
        Over.Children.Add(sizeTag);
        Over.Children.Add(selBox);
        Over.Children.Add(preview);

        BuildTools();
        BuildSwatches();
        BuildModes();
        var S = Kept;
        if (S != null)
        {
            if (!string.IsNullOrEmpty(S.AnnotTool) && S.AnnotTool != "area" && S.AnnotTool != "select") drawTool = S.AnnotTool;
            if (S.AnnotColor is >= 0 and < 9) color = Palette[S.AnnotColor];
        }
        if (App.Me?.S is { } all) size = Math.Clamp(all.AnnotSize, 1, 24);   // the thickness is always kept
        SizeSlider.Value = size;
        SelectColor(color);
        SetShotMode(S?.ShotMode is "free" or "full" ? S.ShotMode : "area", false);
        SelectTool("area");

        SourceInitialized += (_, _) =>
        {
            if (App.Offscreen) { Left = -40000; Top = 0; Width = pw / App.TestScale; Height = ph / App.TestScale; }
            else Native.PlaceWindow(this, virt);
        };
        Loaded += (_, _) =>
        {
            dpi = App.Offscreen ? App.TestScale : VisualTreeHelper.GetDpi(this).DpiScaleX;
            Zoom.ScaleX = Zoom.ScaleY = 1 / dpi;
            LayoutSel();
            if (!App.Offscreen) Native.ForceForeground(this);
            Keyboard.Focus(this);
        };
    }

    /// <summary>The settings, if the user wants the last choices remembered; otherwise null: every screenshot starts fresh (except for the thickness).</summary>
    static Settings Kept => App.Me?.S is { RememberChoices: true } s ? s : null;
    static ModifierKeys Mods => TestMods ?? Keyboard.Modifiers;
    internal static ModifierKeys? TestMods = null;

    bool HasSel => !sel.IsEmpty && sel.Width >= 2 && sel.Height >= 2;

    // ---------- Toolbar ----------
    static FrameworkElement PathIcon(string data, bool filled = false, double thick = 1.6)
    {
        var p = new Path { Data = Geometry.Parse(data), StrokeThickness = thick, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, Width = 18, Height = 18, Stretch = Stretch.None };
        var bind = new System.Windows.Data.Binding("Foreground") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(RadioButton), 1) };
        p.SetBinding(Shape.StrokeProperty, bind);
        if (filled) p.SetBinding(Shape.FillProperty, bind);
        return p;
    }

    void BuildTools()
    {
        var defs = new (string id, string tip, FrameworkElement icon)[]
        {
            ("area", Loc.T("annot.toolArea"), PathIcon("M5,2 L5,13 L16,13 M2,5 L13,5 L13,16")),
            ("select", Loc.T("annot.toolSelect"), PathIcon("M4,2 L4,15 L7.5,11.5 L10,16.5 L12,15.5 L9.6,10.6 L14,10.6 Z", true)),
            ("arrow", Loc.T("annot.toolArrow"), PathIcon("M3,15 L14,4 M8,4 L14,4 L14,10")),
            ("line", Loc.T("annot.toolLine"), PathIcon("M3,15 L15,3")),
            ("rect", Loc.T("annot.toolRect"), PathIcon("M2.5,4.5 L15.5,4.5 L15.5,13.5 L2.5,13.5 Z")),
            ("ellipse", Loc.T("annot.toolEllipse"), PathIcon("M2.5,9 A6.5,5 0 1 1 15.5,9 A6.5,5 0 1 1 2.5,9 Z")),
            ("pen", Loc.T("annot.toolPen"), PathIcon("M3.5,14.5 L4.5,11 L12,3.5 L14.5,6 L7,13.5 Z M10.5,5 L13,7.5")),
            ("marker", Loc.T("annot.toolMarker"), PathIcon("M3,13 C6,9 9,12 15,5", false, 4.5)),
            ("text", Loc.T("annot.toolText"), new TextBlock { Text = "Aa", FontSize = 14, FontWeight = FontWeights.SemiBold }),
            ("step", Loc.T("annot.toolStep"), PathIcon("M9,2.5 A6.5,6.5 0 1 1 8.99,2.5 Z M7.8,6.5 L9.6,5.6 L9.6,12.4")),
            ("pixel", Loc.T("annot.toolPixel"), PathIcon("M3,3 h4 v4 h-4 Z M11,3 h4 v4 h-4 Z M7,7 h4 v4 h-4 Z M3,11 h4 v4 h-4 Z M11,11 h4 v4 h-4 Z", true)),
        };
        foreach (var (id, tip, icon) in defs)
        {
            var b = new RadioButton { Style = (Style)FindResource("ToolBtn"), Content = icon, ToolTip = tip, Tag = id };
            b.Checked += (_, _) => SetTool(id);
            Tools.Children.Add(b);
            toolBtns[id] = b;
            if (id == "select") Tools.Children.Add(new Border { Style = (Style)FindResource("Sep") });
        }
    }

    void BuildModes()
    {
        bool many = mons.Count > 1;
        var defs = new (string id, string label, string tip, FrameworkElement icon)[]
        {
            ("area", Loc.T("annot.modeArea"), Loc.T("annot.modeAreaTip"), PathIcon("M2.5,5 V2.5 H5 M8,2.5 H10 M13,2.5 H15.5 V5 M15.5,8 V10 M15.5,13 V15.5 H13 M10,15.5 H8 M5,15.5 H2.5 V13 M2.5,10 V8")),
            ("free", Loc.T("annot.modeFree"), Loc.T("annot.modeFreeTip"), PathIcon("M9,3 C14,2.5 16.5,5.5 15.5,8.5 C14.5,11.5 10,12 7,11.5 C3.5,11 1.5,8.5 2.5,6 C3.3,4 5.5,3.2 9,3 Z M6.5,11.5 C5.5,13 6.5,15 8.5,15.5")),
            ("full", Loc.T("annot.modeFull"), Loc.T(many ? "annot.modeFullTipMany" : "annot.modeFullTip"), PathIcon("M2,3 H16 V12.5 H2 Z M6.5,15.5 H11.5 M9,12.5 V15.5")),
        };
        foreach (var (id, label, tip, icon) in defs)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            icon.Margin = new Thickness(0, 0, 6, 0); icon.VerticalAlignment = VerticalAlignment.Center;
            sp.Children.Add(icon);
            sp.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            var b = new RadioButton { Style = (Style)FindResource("ModeBtn"), Content = sp, ToolTip = tip, Tag = id };
            // Click (not Checked): "Full screen" takes the screen even when it is already the chosen mode
            b.Click += (_, _) => { SetShotMode(id, true); if (id == "full") SelectScreen(null, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)); };
            Modes.Children.Add(b);
            modeBtns[id] = b;
        }
    }

    /// <summary>How the next selection is made. user: chosen by the user (kept if the setting is on).</summary>
    public void SetShotMode(string id, bool user)
    {
        shotMode = id;
        if (modeBtns.TryGetValue(id, out var b)) b.IsChecked = true;
        HintText.Text = Loc.T(id switch { "free" => "annot.hintFree", "full" => mons.Count > 1 ? "annot.hintFullMany" : "annot.hintFull", _ => "annot.hint" });
        if (user && Kept is { } st && st.ShotMode != id) { st.ShotMode = id; st.Save(); }
        if (IsLoaded) PlaceHint();
    }

    /// <summary>Full screen: selects the screen under <paramref name="px"/> (pixels; null = under the mouse), or all screens.</summary>
    void SelectScreen(Point? px, bool all)
    {
        if (all) { SetSelection(virt); return; }
        Native.POINT c;
        if (px is { } q) c = new Native.POINT { X = (int)q.X + virt.Left, Y = (int)q.Y + virt.Top };
        else Native.GetCursorPos(out c);
        var m = mons.FirstOrDefault(x => c.X >= x.Bounds.Left && c.X < x.Bounds.Right && c.Y >= x.Bounds.Top && c.Y < x.Bounds.Bottom) ?? topMon ?? mons[0];
        SetSelection(m.Bounds);
    }

    void BuildSwatches()
    {
        for (int i = 0; i < Palette.Length; i++)
        {
            var c = Palette[i]; int idx = i;
            var b = new RadioButton { Style = (Style)FindResource("Swatch"), Background = new SolidColorBrush(c), Tag = c, ToolTip = Loc.F("annot.color", i + 1) };
            b.Checked += (_, _) =>
            {
                color = c;
                if (Kept is { } k) { k.AnnotColor = idx; k.Save(); }
                if (editing != null) { editing.Foreground = Solid(fill ? Contrast(c) : c); if (fill) editing.Background = Solid(c); }
                ApplyStyleToSelected();
                if (tool == "area" && HasSel) SelectTool(drawTool); // picking a color means the user wants to draw
            };
            Swatches.Children.Add(b);
        }
    }

    void SelectTool(string id) { if (toolBtns.TryGetValue(id, out var b)) { if (b.IsChecked == true) SetTool(id); else b.IsChecked = true; } }
    void SelectColor(Color c) { foreach (RadioButton b in Swatches.Children) if ((Color)b.Tag == c) b.IsChecked = true; }

    void SetTool(string id)
    {
        CommitText();
        tool = id;
        if (id is not ("area" or "select")) drawTool = id;
        if (id != "select") Select(null);
        UpdateCursor(null);
        ModeBar.Visibility = id == "area" && selMode != SelMode.New ? Visibility.Visible : Visibility.Collapsed;
        if (IsLoaded) PlaceHint();
        if (Kept is { } k && id is not ("area" or "select")) { k.AnnotTool = id; k.Save(); }
    }

    void Size_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        size = Math.Round(e.NewValue);
        if (SizeValue != null) SizeValue.Text = size.ToString("0");
        if (IsLoaded && App.Me?.S is { } k) { k.AnnotSize = (int)size; k.Save(); }
        if (editing != null) editing.FontSize = FontSizeFor(size);
        ApplyStyleToSelected();
    }

    void Fill_Click(object s, RoutedEventArgs e) { fill = FillBtn.IsChecked == true; ApplyStyleToSelected(); }

    static double FontSizeFor(double s) => 12 + s * 2.5;
    static Brush Solid(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    Brush FillBrush => Solid(Color.FromArgb(0x55, color.R, color.G, color.B));
    static Color Contrast(Color c) => (c.R * 0.299 + c.G * 0.587 + c.B * 0.114) > 150 ? Color.FromRgb(0x11, 0x12, 0x15) : Colors.White;

    // ---------- Selection (rotatable) ----------
    Rect ToDip(Rect px) => new(px.X / dpi, px.Y / dpi, px.Width / dpi, px.Height / dpi);

    Point Center => new(sel.X + sel.Width / 2, sel.Y + sel.Height / 2);
    /// <summary>Screen point → unrotated selection coordinate.</summary>
    Point ToLocal(Point p) => angle == 0 ? p : Rot(p, Center, -angle);
    Point ToWorld(Point p) => angle == 0 ? p : Rot(p, Center, angle);
    bool InSel(Point p) => HasSel && (lasso != null ? LassoGeo.FillContains(p) : sel.Contains(ToLocal(p)));
    Geometry LassoGeo => lassoGeo ??= LassoGeometry(lasso, 0, 0);

    /// <summary>The outer edge of the filled freeform shape: self-crossings and loops inside it leave no lines.</summary>
    Geometry LassoOutline
    {
        get
        {
            var g = LassoGeo;
            if (!ReferenceEquals(g, lassoOutlineOf)) { lassoOutline = g.GetOutlinedPathGeometry(); lassoOutline.Freeze(); lassoOutlineOf = g; }
            return lassoOutline;
        }
    }

    /// <summary>The stroke being drawn, open (no closing line across the shape yet).</summary>
    static Geometry OpenLine(List<Point> pts)
    {
        var sg = new StreamGeometry();
        using (var c = sg.Open()) { c.BeginFigure(pts[0], false, false); c.PolyLineTo(pts.Skip(1).ToList(), true, true); }
        sg.Freeze();
        return sg;
    }

    /// <summary>The freeform outline as a closed shape (nonzero fill: a loop that crosses itself stays filled).</summary>
    static Geometry LassoGeometry(List<Point> pts, double dx, double dy)
    {
        var f = new PathFigure { StartPoint = new Point(pts[0].X - dx, pts[0].Y - dy), IsClosed = true, IsFilled = true };
        f.Segments.Add(new PolyLineSegment(pts.Skip(1).Select(q => new Point(q.X - dx, q.Y - dy)), true));
        var g = new PathGeometry { FillRule = FillRule.Nonzero }; g.Figures.Add(f); g.Freeze();
        return g;
    }

    Point[] Corners() => new[] { sel.TopLeft, sel.TopRight, sel.BottomRight, sel.BottomLeft }.Select(ToWorld).ToArray();
    Rect WorldBounds()
    {
        var c = Corners();
        double l = c.Min(q => q.X), t = c.Min(q => q.Y), r = c.Max(q => q.X), b = c.Max(q => q.Y);
        return new Rect(new Point(l, t), new Point(r, b));
    }
    Point[] HandleLocals()
    {
        double cx = sel.X + sel.Width / 2, cy = sel.Y + sel.Height / 2;
        return new[] { sel.TopLeft, new Point(cx, sel.Top), sel.TopRight, new Point(sel.Right, cy), sel.BottomRight, new Point(cx, sel.Bottom), sel.BottomLeft, new Point(sel.Left, cy) };
    }
    Point RotHandleLocal => new(sel.X + sel.Width / 2, sel.Top - 30 * dpi);

    static Geometry Poly(Point[] pts, double dx = 0, double dy = 0)
    {
        var f = new PathFigure { StartPoint = new Point(pts[0].X - dx, pts[0].Y - dy), IsClosed = true, IsFilled = true };
        f.Segments.Add(new PolyLineSegment(pts.Skip(1).Select(q => new Point(q.X - dx, q.Y - dy)), true));
        var g = new PathGeometry(); g.Figures.Add(f); g.Freeze();
        return g;
    }

    void LayoutSel()
    {
        double k = dpi; // The Over layer is scaled by 1/dpi: multiply to keep a constant on-screen size
        bool has = HasSel;
        // Dimming: whole screen with a hole for the selection (even-odd fill; works for rotated selections too)
        bool free = lasso != null && lasso.Count >= 2;
        if (free && lasso.Count >= 3)
        {
            // freeform (drawing or finished): the screen minus the filled outline (nonzero: where the stroke crosses
            // itself the inside stays clear, it doesn't turn dark again)
            var cg = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, pw, ph)), LassoGeo);
            cg.Freeze();
            dim.Data = cg;
        }
        else
        {
            var gg = new GeometryGroup { FillRule = FillRule.EvenOdd };
            gg.Children.Add(new RectangleGeometry(new Rect(0, 0, pw, ph)));
            if (has && !free) gg.Children.Add(Poly(Corners()));
            gg.Freeze();
            dim.Data = gg;
        }

        var vis = has || free ? Visibility.Visible : Visibility.Collapsed;
        var hvis = has && lasso == null ? Visibility.Visible : Visibility.Collapsed; // a freeform shape is moved, not resized or rotated
        selLine.Visibility = free ? Visibility.Collapsed : vis;
        lassoLine.Visibility = free ? Visibility.Visible : Visibility.Collapsed;
        sizeTag.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        rotHandle.Visibility = rotStem.Visibility = hvis;
        foreach (var h in handles) h.Visibility = hvis;
        Bar.Visibility = Side.Visibility = has && selMode != SelMode.New ? Visibility.Visible : Visibility.Collapsed;
        ModeBar.Visibility = tool == "area" && selMode != SelMode.New ? Visibility.Visible : Visibility.Collapsed;
        Hint.Visibility = has || free ? Visibility.Collapsed : Visibility.Visible;
        PlaceHint();
        selLine.StrokeThickness = 1.5 * k;
        lassoLine.StrokeThickness = 1.5 * k;
        if (free) lassoLine.Data = selMode == SelMode.New ? OpenLine(lasso) : LassoOutline;
        if (!has) return;

        if (!free) selLine.Points = new PointCollection(Corners());
        double hs = 8 * k;
        var hl = HandleLocals();
        for (int i = 0; i < 8; i++)
        {
            var h = handles[i]; h.Width = h.Height = hs; h.StrokeThickness = 1.2 * k; h.RadiusX = h.RadiusY = 2 * k;
            var w = ToWorld(hl[i]);
            Canvas.SetLeft(h, w.X - hs / 2); Canvas.SetTop(h, w.Y - hs / 2);
            h.RenderTransformOrigin = new Point(0.5, 0.5);
            h.RenderTransform = new RotateTransform(angle);
        }
        // Rotation handle: a stem going up from the middle of the top edge + a circle
        var top = ToWorld(hl[1]); var rh = ToWorld(RotHandleLocal);
        rotStem.X1 = top.X; rotStem.Y1 = top.Y; rotStem.X2 = rh.X; rotStem.Y2 = rh.Y; rotStem.StrokeThickness = 1.2 * k;
        double rs = 12 * k; rotHandle.Width = rotHandle.Height = rs; rotHandle.StrokeThickness = 1.5 * k;
        Canvas.SetLeft(rotHandle, rh.X - rs / 2); Canvas.SetTop(rotHandle, rh.Y - rs / 2);

        var r = SelPx();
        sizeText.Text = angle == 0 ? $"{r.Width} × {r.Height}" : $"{Math.Round(sel.Width)} × {Math.Round(sel.Height)}  ·  {angle:0.#}°";
        sizeText.FontSize = 12 * k;
        sizeTag.Padding = new Thickness(6 * k, 2 * k, 6 * k, 2 * k);
        sizeTag.CornerRadius = new CornerRadius(5 * k);
        sizeTag.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var wb = WorldBounds();
        double tagTop = lasso != null ? wb.Top : Math.Min(wb.Top, rh.Y - rs / 2);
        double ty = tagTop - sizeTag.DesiredSize.Height - 6 * k;
        if (ty < 2) ty = wb.Top + 6 * k;
        Canvas.SetLeft(sizeTag, Math.Max(2, wb.Left)); Canvas.SetTop(sizeTag, ty);

        PlaceBars();
        ShowSelBox();
    }

    /// <summary>Mode pill at the top centre of the screen under the mouse, the hint below it (they follow the mouse until something is selected).</summary>
    void PlaceHint()
    {
        bool hint = Hint.Visibility == Visibility.Visible, bar = ModeBar.Visibility == Visibility.Visible;
        if (!hint && !bar) return;
        if (topMon == null || (hint && selMode == SelMode.None && !PinTop))
        {
            Native.GetCursorPos(out var c);
            topMon = mons.FirstOrDefault(x => c.X >= x.Bounds.Left && c.X < x.Bounds.Right && c.Y >= x.Bounds.Top && c.Y < x.Bounds.Bottom) ?? topMon ?? mons.FirstOrDefault(x => x.Primary) ?? mons[0];
        }
        var m = topMon;
        var md = ToDip(new Rect(m.Bounds.Left - virt.Left, m.Bounds.Top - virt.Top, m.Bounds.W, m.Bounds.H));
        double y = md.Y + 18;
        if (bar)
        {
            ModeBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(ModeBar, md.X + (md.Width - ModeBar.DesiredSize.Width) / 2);
            Canvas.SetTop(ModeBar, y);
            y += ModeBar.DesiredSize.Height + 8;
        }
        if (hint)
        {
            Hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(Hint, md.X + (md.Width - Hint.DesiredSize.Width) / 2);
            Canvas.SetTop(Hint, y);
        }
    }

    void PlaceBars()
    {
        if (Bar.Visibility != Visibility.Visible) return;
        var wbPx = WorldBounds();
        var s = ToDip(wbPx);
        // Keep the toolbars on the screen the selection is on (a full-screen selection must not push them onto the next screen)
        int cx = (int)(wbPx.X + wbPx.Width / 2) + virt.Left, cy = (int)(wbPx.Y + wbPx.Height / 2) + virt.Top;
        var m = mons.FirstOrDefault(x => cx >= x.Bounds.Left && cx < x.Bounds.Right && cy >= x.Bounds.Top && cy < x.Bounds.Bottom);
        var area = m != null ? ToDip(new Rect(m.Bounds.Left - virt.Left, m.Bounds.Top - virt.Top, m.Bounds.W, m.Bounds.H))
                             : new Rect(0, 0, ActualWidth > 0 ? ActualWidth : pw / dpi, ActualHeight > 0 ? ActualHeight : ph / dpi);
        double L = area.Left + 4, T = area.Top + 4, R = area.Right - 4, B = area.Bottom - 4;
        Bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Side.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double bw = Bar.DesiredSize.Width, bh = Bar.DesiredSize.Height, sw = Side.DesiredSize.Width, sh = Side.DesiredSize.Height;

        double bx = Math.Clamp(s.Right - bw, L, Math.Max(L, R - bw));
        double by = s.Bottom + 8;
        if (by + bh > B) by = s.Top - bh - 8;
        if (by < T) by = Math.Max(T, s.Bottom - bh - 8);
        Canvas.SetLeft(Bar, bx); Canvas.SetTop(Bar, by);

        double sx = s.Right + 8;
        if (sx + sw > R) sx = s.Left - sw - 8;
        if (sx < L) sx = Math.Max(L, s.Right - sw - 8);
        double sy = Math.Clamp(s.Top, T, Math.Max(T, B - sh));
        Canvas.SetLeft(Side, sx); Canvas.SetTop(Side, sy);
    }

    /// <summary>Pixel box of the output: the selection itself, or its bounding box when rotated.</summary>
    Int32Rect SelPx()
    {
        var b = angle == 0 ? sel : WorldBounds();
        int x = (int)Math.Floor(b.X + 0.5), y = (int)Math.Floor(b.Y + 0.5);
        int w = (int)Math.Round(b.Right) - x, h = (int)Math.Round(b.Bottom) - y;
        if (angle != 0 || lasso != null) { x = (int)Math.Floor(b.X); y = (int)Math.Floor(b.Y); w = (int)Math.Ceiling(b.Right) - x; h = (int)Math.Ceiling(b.Bottom) - y; }
        int x0 = Math.Clamp(x, 0, pw - 1), y0 = Math.Clamp(y, 0, ph - 1);
        w -= x0 - x; h -= y0 - y;
        return new Int32Rect(x0, y0, Math.Clamp(w, 1, pw - x0), Math.Clamp(h, 1, ph - y0));
    }

    /// <summary>0-7 edge/corner handle, 8 rotation handle, -1 none.</summary>
    int HandleAt(Point p)
    {
        if (!HasSel || lasso != null) return -1;
        double tol = 9 * dpi;
        if ((ToWorld(RotHandleLocal) - p).Length <= tol + 2) return 8;
        var hl = HandleLocals();
        for (int i = 0; i < 8; i++) if ((ToWorld(hl[i]) - p).Length <= tol) return i;
        return -1;
    }

    /// <summary>Is the point on the selection border (to grab and move it with any tool)?</summary>
    bool OnBorder(Point p)
    {
        if (!HasSel) return false;
        if (lasso != null) return LassoGeo.StrokeContains(new Pen(Brushes.Black, 14 * dpi), p);
        var l = ToLocal(p); double b = 7 * dpi;
        return Rect.Inflate(sel, b, b).Contains(l) && !(sel.Width > 2 * b && sel.Height > 2 * b && Rect.Inflate(sel, -b, -b).Contains(l));
    }

    void UpdateCursor(Point? p)
    {
        Cursor c = tool switch { "select" => Cursors.Arrow, "text" => Cursors.IBeam, _ => Cursors.Cross };
        if (p is { } q)
        {
            int h = HandleAt(q);
            if (h == 8) c = Cursors.Hand;
            else if (h >= 0)
            {
                // Nearest resize cursor for the current rotation
                int idx = (int)Math.Round((((h is 0 or 4 ? 45 : h is 2 or 6 ? 135 : h is 1 or 5 ? 90 : 0) + angle) % 180 + 180) % 180 / 45.0) % 4;
                c = idx switch { 0 => Cursors.SizeWE, 1 => Cursors.SizeNWSE, 2 => Cursors.SizeNS, _ => Cursors.SizeNESW };
            }
            else if (OnBorder(q) || (tool == "area" && InSel(q)) || (HasSel && Grab(q) != null)) c = Cursors.SizeAll;
        }
        Ink.Cursor = c;
    }

    /// <summary>For tests / Ctrl+A: set the area in physical screen coordinates.</summary>
    public void SetSelection(Native.RECT r)
    {
        sel = new Rect(r.Left - virt.Left, r.Top - virt.Top, r.W, r.H);
        sel.Intersect(new Rect(0, 0, pw, ph));
        angle = 0; lasso = null; lassoGeo = null;
        if (tool == "area" && HasSel) SelectTool(drawTool);
        LayoutSel();
    }

    /// <summary>Rotate the selection (degrees). For tests and the keyboard.</summary>
    public void SetRotation(double deg)
    {
        if (lasso != null) return; // a freeform shape is not rotated
        angle = Math.Round(((deg % 360) + 540) % 360 - 180, 1);
        if (Math.Abs(angle) < 0.05) angle = 0;
        LayoutSel();
    }

    // ---------- Mouse ----------
    Point ClampFull(Point p) => new(Math.Clamp(p.X, 0, pw), Math.Clamp(p.Y, 0, ph));
    Point ClampSel(Point p)
    {
        if (!HasSel) return ClampFull(p);
        var b = WorldBounds();
        return new(Math.Clamp(p.X, Math.Max(0, b.Left), Math.Min(pw, b.Right)), Math.Clamp(p.Y, Math.Max(0, b.Top), Math.Min(ph, b.Bottom)));
    }

    void BeginSel(SelMode m, Point raw)
    {
        selMode = m; anchor = raw; startSel = sel; startAngle = angle; startLasso = lasso?.ToList();
        Hold();
        LayoutSel();
    }

    void Hold() { if (!App.Offscreen) Ink.CaptureMouse(); }

    void Ink_Down(object s, MouseButtonEventArgs e)
    {
        var raw = e.GetPosition(Ink);
        if (editing != null && !editing.IsMouseOver) { CommitText(); if (tool == "text") { e.Handled = true; return; } }
        if (editing != null) return;
        e.Handled = true;
        Down(raw, e.ClickCount);
    }

    void Down(Point raw, int clicks = 1)
    {
        // Handles and the border work with every tool: resize / rotate / move
        int hidx = HandleAt(raw);
        if (hidx == 8) { BeginSel(SelMode.Rotate, raw); return; }
        if (hidx >= 0) { handle = hidx; BeginSel(SelMode.Resize, raw); return; }
        if (OnBorder(raw)) { BeginSel(SelMode.Move, raw); return; }

        if (!HasSel || tool == "area")
        {
            if (InSel(raw))
            {
                if (clicks == 2) { CopyAndClose(); return; }
                BeginSel(SelMode.Move, raw);
            }
            else if (shotMode == "full") SelectScreen(raw, Mods.HasFlag(ModifierKeys.Shift));
            else
            {
                angle = 0;
                var c0 = ClampFull(raw);
                lasso = shotMode == "free" ? new List<Point> { c0 } : null; lassoGeo = null;
                sel = new Rect(c0, c0);
                BeginSel(SelMode.New, c0);
            }
            return;
        }

        var hit = Grab(raw);
        bool clickAdds = tool is "text" or "step" && InSel(raw);
        if (hit != null && !clickAdds) { BeginDrag(hit, raw); return; }
        Select(null); // a colour picked from now on is for the next drawing
        if (!InSel(raw)) return; // drawing only inside the area
        var p = ClampSel(raw);

        if (tool == "select") { BeginSel(SelMode.Move, raw); return; } // drag from an empty spot: move the area
        if (clickAdds)
        {
            // Click adds; press and drag moves the drawing under the mouse or the area
            pendingClick = true; pendingItem = hit; anchor = raw; p0 = p;
            Hold();
            return;
        }

        drawing = true; p0 = p; cur = null;
        switch (tool)
        {
            case "pen":
            case "marker":
                bool mk = tool == "marker";
                var pl = new Polyline
                {
                    Stroke = mk ? Solid(Color.FromArgb(0x66, color.R, color.G, color.B)) : Solid(color),
                    StrokeThickness = mk ? size * 3 + 8 : size,
                    StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = mk ? PenLineCap.Square : PenLineCap.Round, StrokeEndLineCap = mk ? PenLineCap.Square : PenLineCap.Round,
                    Tag = tool,
                };
                pl.Points.Add(p);
                cur = pl;
                break;
            case "line":
            case "arrow":
                cur = new Path { Stroke = Solid(color), Fill = Solid(color), StrokeThickness = size, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, Tag = tool };
                break;
            case "rect":
                cur = new Rectangle { Stroke = Solid(color), StrokeThickness = size, Fill = fill ? FillBrush : null, RadiusX = Math.Min(6, size * 0.6), RadiusY = Math.Min(6, size * 0.6), Tag = tool };
                break;
            case "ellipse":
                cur = new Ellipse { Stroke = Solid(color), StrokeThickness = size, Fill = fill ? FillBrush : null, Tag = tool };
                break;
            case "pixel":
                preview.StrokeThickness = 1.5 * dpi;
                preview.Visibility = Visibility.Visible;
                Place(preview, new Rect(p, p));
                break;
        }
        if (cur != null) { cur.RenderTransform = new TranslateTransform(); Ink.Children.Add(cur); UpdateShape(p, Mods.HasFlag(ModifierKeys.Shift)); }
        Hold();
    }

    void BeginDrag(FrameworkElement el, Point raw)
    {
        Select(el);
        dragging = true; dragMoved = false; dragStart = raw;
        var tt = Translate(el);
        dragX0 = tt.X; dragY0 = tt.Y;
        Hold();
    }

    void Ink_Move(object s, MouseEventArgs e) => Moved(e.GetPosition(Ink));

    void Moved(Point raw)
    {
        if (pendingClick)
        {
            // Held and moved more than 5 pixels: move the area instead of adding
            if ((raw - anchor).Length > 5 * dpi)
            {
                pendingClick = false;
                if (pendingItem != null) { BeginDrag(pendingItem, anchor); pendingItem = null; }
                else { Select(null); BeginSel(SelMode.Move, anchor); }
            }
            else return;
        }
        if (selMode != SelMode.None)
        {
            var p = ClampFull(raw);
            switch (selMode)
            {
                case SelMode.New:
                    if (lasso != null)
                    {
                        if ((p - lasso[^1]).Length < 1.5 * dpi) return;
                        lasso.Add(p); lassoGeo = null;
                        sel = BoundsOf(lasso);
                    }
                    else sel = new Rect(anchor, p);
                    break;
                case SelMode.Move:
                    double dx = raw.X - anchor.X, dy = raw.Y - anchor.Y;
                    if (angle == 0)
                    {
                        dx = Math.Clamp(startSel.X + dx, 0, pw - startSel.Width) - startSel.X;
                        dy = Math.Clamp(startSel.Y + dy, 0, ph - startSel.Height) - startSel.Y;
                    }
                    else
                    {
                        // When rotated, keep the center on screen
                        var c0 = new Point(startSel.X + startSel.Width / 2, startSel.Y + startSel.Height / 2);
                        dx = Math.Clamp(c0.X + dx, 0, pw) - c0.X; dy = Math.Clamp(c0.Y + dy, 0, ph) - c0.Y;
                    }
                    sel = new Rect(startSel.X + dx, startSel.Y + dy, startSel.Width, startSel.Height);
                    if (startLasso != null) { lasso = startLasso.Select(q => new Point(q.X + dx, q.Y + dy)).ToList(); lassoGeo = null; }
                    break;
                case SelMode.Resize:
                {
                    // In the rotated frame: the opposite edge stays fixed
                    var c0 = new Point(startSel.X + startSel.Width / 2, startSel.Y + startSel.Height / 2);
                    var lp = Rot(raw, c0, -startAngle);
                    double l = startSel.Left, t = startSel.Top, r = startSel.Right, b = startSel.Bottom;
                    if (handle is 0 or 6 or 7) l = lp.X;
                    if (handle is 2 or 3 or 4) r = lp.X;
                    if (handle is 0 or 1 or 2) t = lp.Y;
                    if (handle is 4 or 5 or 6) b = lp.Y;
                    var nl = new Rect(new Point(l, t), new Point(r, b));
                    var nc = Rot(new Point(nl.X + nl.Width / 2, nl.Y + nl.Height / 2), c0, startAngle);
                    sel = new Rect(nc.X - nl.Width / 2, nc.Y - nl.Height / 2, nl.Width, nl.Height);
                    break;
                }
                case SelMode.Rotate:
                {
                    var c0 = Center;
                    double a0 = Math.Atan2(anchor.Y - c0.Y, anchor.X - c0.X), a1 = Math.Atan2(raw.Y - c0.Y, raw.X - c0.X);
                    double a = startAngle + (a1 - a0) * 180 / Math.PI;
                    if (Mods.HasFlag(ModifierKeys.Shift)) a = Math.Round(a / 15) * 15;
                    else foreach (var snap in new double[] { 0, 90, -90, 180, -180 }) if (Math.Abs(a - snap) < 2) a = snap; // snap to straight angles
                    angle = 0; SetRotation(a);
                    return;
                }
            }
            LayoutSel();
            return;
        }
        if (dragging && selected != null)
        {
            if (!dragMoved && (raw - dragStart).Length < 3 * dpi) return; // a click only selects
            dragMoved = true;
            var to = ClampFull(raw); // the grabbed point stays on the picture, so a drawing can't get lost
            MoveTo(selected, dragX0 + (to.X - dragStart.X), dragY0 + (to.Y - dragStart.Y));
            return;
        }
        if (!drawing) { UpdateCursor(raw); if (!HasSel) PlaceHint(); return; }
        var q = ClampSel(raw);
        if (tool == "pixel") { Place(preview, new Rect(p0, q)); return; }
        UpdateShape(q, Mods.HasFlag(ModifierKeys.Shift));
    }

    void Ink_Up(object s, MouseButtonEventArgs e) { Ink.ReleaseMouseCapture(); Up(e.GetPosition(Ink)); }

    void Up(Point raw)
    {
        if (pendingClick)
        {
            pendingClick = false; pendingItem = null;
            if (tool == "text") StartText(p0); else AddStep(p0);
            return;
        }
        if (selMode != SelMode.None)
        {
            var m = selMode; selMode = SelMode.None; handle = -1;
            if (m == SelMode.New && lasso != null && lasso.Count < 3) sel = Rect.Empty;
            else if (m == SelMode.New && lasso != null) { lasso = CleanLasso(lasso, dpi); lassoGeo = null; sel = BoundsOf(lasso); }
            if (sel.Width < 4 || sel.Height < 4)
            {
                sel = m == SelMode.New ? Rect.Empty : startSel;
                if (m != SelMode.New) angle = startAngle;
                lasso = m == SelMode.New ? null : startLasso;
            }
            lassoGeo = null;
            // After the first selection, switch straight to drawing
            if (m == SelMode.New && HasSel && tool == "area") SelectTool(drawTool);
            LayoutSel();
            return;
        }
        if (dragging)
        {
            dragging = false;
            if (selected == null || !dragMoved) return;
            var el = selected; var tt = Translate(el);
            double x0 = dragX0, y0 = dragY0, x1 = tt.X, y1 = tt.Y;
            if (Math.Abs(x1 - x0) + Math.Abs(y1 - y0) > 0.5) Push(new Act(() => MoveTo(el, x0, y0), () => MoveTo(el, x1, y1)));
            // Moved on the way with a drawing tool: let go of it, so the next colour is for the next drawing
            if (tool != "select") Select(null);
            UpdateCursor(raw);
            return;
        }
        if (!drawing) return;
        drawing = false;
        var p = ClampSel(raw);
        if (tool == "pixel")
        {
            preview.Visibility = Visibility.Collapsed;
            var r = new Rect(p0, p);
            if (r.Width >= 4 && r.Height >= 4) AddElement(MakePixelate(r));
            return;
        }
        if (cur == null) return;
        var bb = Bounds(cur);
        Ink.Children.Remove(cur);
        if (!(bb.Width < 3 && bb.Height < 3 && tool is not ("pen" or "marker"))) AddElement(cur);
        cur = null;
    }

    void Ink_RightUp(object s, MouseButtonEventArgs e)
    {
        // Right click: deselect the selected drawing; close if there are no drawings
        if (selected != null) Select(null);
        else if (undo.Count == 0) Close();
    }

    void UpdateShape(Point p, bool shift)
    {
        switch (cur)
        {
            case Polyline pl:
                if ((p - pl.Points[^1]).Length >= 1) pl.Points.Add(p);
                break;
            case Path path:
                var q = shift ? Snap45(p0, p) : p;
                path.Data = (string)path.Tag == "arrow" ? ArrowGeometry(p0, q, size) : new LineGeometry(p0, q);
                break;
            case Rectangle or Ellipse:
                var r = new Rect(p0, p);
                if (shift)
                {
                    double d = Math.Max(r.Width, r.Height);
                    r = new Rect(p.X < p0.X ? p0.X - d : p0.X, p.Y < p0.Y ? p0.Y - d : p0.Y, d, d);
                }
                Place(cur, r);
                break;
        }
    }

    static Geometry ArrowGeometry(Point a, Point b, double t)
    {
        var v = b - a;
        double len = v.Length;
        var g = new GeometryGroup();
        if (len < 1) { g.Children.Add(new LineGeometry(a, b)); return g; }
        v /= len;
        double head = Math.Min(len * 0.6, Math.Max(12, t * 4.2)), half = head * 0.48;
        var nrm = new Vector(-v.Y, v.X);
        var baseP = b - v * head;
        g.Children.Add(new LineGeometry(a, b - v * (head * 0.6)));
        var fig = new PathFigure { StartPoint = b, IsClosed = true, IsFilled = true };
        fig.Segments.Add(new PolyLineSegment(new[] { baseP + nrm * half, b - v * (head * 0.78), baseP - nrm * half }, true));
        var pg = new PathGeometry(); pg.Figures.Add(fig);
        g.Children.Add(pg);
        return g;
    }

    static void Place(FrameworkElement e, Rect r)
    {
        Canvas.SetLeft(e, r.X); Canvas.SetTop(e, r.Y);
        e.Width = Math.Max(0, r.Width); e.Height = Math.Max(0, r.Height);
    }

    // ---------- Special elements ----------
    FrameworkElement MakePixelate(Rect r)
    {
        int x = Math.Clamp((int)Math.Floor(r.X), 0, pw - 1), y = Math.Clamp((int)Math.Floor(r.Y), 0, ph - 1);
        int w = Math.Max(1, Math.Min(pw - x, (int)Math.Ceiling(r.Width))), h = Math.Max(1, Math.Min(ph - y, (int)Math.Ceiling(r.Height)));
        var m = new Mosaic(src, new Int32Rect(x, y, w, h), Math.Max(4, size * 2)) { Tag = "pixel", RenderTransform = new TranslateTransform() };
        m.At(0, 0);
        return m;
    }

    /// <summary>Hides what is below it with big squares. Moved, it hides what is below its new place.</summary>
    sealed class Mosaic : Image
    {
        readonly BitmapSource picture; readonly Int32Rect home; readonly double block;

        public Mosaic(BitmapSource picture, Int32Rect home, double block)
        {
            this.picture = picture; this.home = home; this.block = block;
            Stretch = Stretch.Fill;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        }

        /// <summary>Moved by whole pixels from where it was drawn; the part outside the picture is left out.</summary>
        public void At(int dx, int dy)
        {
            int l = Math.Max(0, home.X + dx), t = Math.Max(0, home.Y + dy);
            int w = Math.Min(picture.PixelWidth, home.X + dx + home.Width) - l, h = Math.Min(picture.PixelHeight, home.Y + dy + home.Height) - t;
            if (w <= 0 || h <= 0) { Source = null; Place(this, new Rect(l - dx, t - dy, 0, 0)); return; }
            var crop = new CroppedBitmap(picture, new Int32Rect(l, t, w, h));
            var small = new TransformedBitmap(crop, new ScaleTransform(Math.Max(1.0 / w, 1 / block), Math.Max(1.0 / h, 1 / block)));
            small.Freeze();
            Source = small;
            Place(this, new Rect(l - dx, t - dy, w, h));
        }
    }

    void AddStep(Point p)
    {
        int n = Ink.Children.OfType<FrameworkElement>().Count(e => (e.Tag as string) == "step") + 1;
        double d = 22 + size * 2.4;
        var g = new Grid { Width = d, Height = d, Tag = "step" };
        g.Children.Add(new Ellipse { Fill = Solid(color), Stroke = Solid(Colors.White), StrokeThickness = Math.Max(1.5, d / 14) });
        g.Children.Add(new TextBlock { Text = n.ToString(), Foreground = Solid(Contrast(color)), FontWeight = FontWeights.Bold, FontSize = d * 0.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Segoe UI") });
        g.Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.45 };
        Canvas.SetLeft(g, p.X - d / 2); Canvas.SetTop(g, p.Y - d / 2);
        g.RenderTransform = new TranslateTransform();
        AddElement(g);
    }

    void StartText(Point p)
    {
        editing = new TextBox
        {
            Foreground = Solid(fill ? Contrast(color) : color), Background = fill ? Solid(color) : Solid(Color.FromArgb(0x30, 0, 0, 0)),
            BorderBrush = (Brush)FindResource("Accent"), BorderThickness = new Thickness(1), FontSize = FontSizeFor(size), FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Segoe UI"), MinWidth = 60, Padding = new Thickness(3, 1, 3, 1), AcceptsReturn = true,
            CaretBrush = Solid(fill ? Contrast(color) : color), Style = null, Template = null,
        };
        Canvas.SetLeft(editing, p.X); Canvas.SetTop(editing, p.Y - FontSizeFor(size) * 0.65);
        editing.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { CommitText(); e.Handled = true; }
            else if (e.Key == Key.Escape) { Ink.Children.Remove(editing); editing = null; Keyboard.Focus(this); e.Handled = true; }
        };
        editing.LostKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(CommitText);
        Ink.Children.Add(editing);
        editing.Focus();
        Keyboard.Focus(editing);
    }

    void CommitText()
    {
        if (editing == null) return;
        var tb = editing; editing = null;
        double left = Canvas.GetLeft(tb), top = Canvas.GetTop(tb);
        Ink.Children.Remove(tb);
        Keyboard.Focus(this);
        var text = tb.Text.TrimEnd();
        if (string.IsNullOrWhiteSpace(text)) return;
        var block = new TextBlock { Text = text, Foreground = tb.Foreground, FontSize = tb.FontSize, FontWeight = FontWeights.SemiBold, FontFamily = tb.FontFamily, Padding = new Thickness(4, 2, 4, 2) };
        FrameworkElement el;
        if (tb.Background is SolidColorBrush bg && bg.Color.A == 0xFF)
            el = new Border { Background = bg, CornerRadius = new CornerRadius(Math.Min(8, tb.FontSize * 0.3)), Child = block, Tag = "text" };
        else
        {
            block.Tag = "text";
            var fc = ((SolidColorBrush)tb.Foreground).Color;
            block.Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 1, Opacity = 0.6, Color = Contrast(fc) == Colors.White ? Colors.Black : Colors.White };
            el = block;
        }
        Canvas.SetLeft(el, left); Canvas.SetTop(el, top);
        el.RenderTransform = new TranslateTransform();
        AddElement(el);
    }

    // ---------- Element management ----------
    void AddElement(FrameworkElement el)
    {
        if (el.RenderTransform is not TranslateTransform) el.RenderTransform = new TranslateTransform();
        Ink.Children.Add(el);
        Push(new Act(() => { Ink.Children.Remove(el); if (selected == el) Select(null); }, () => Ink.Children.Add(el)));
    }

    void Push(Act a) { undo.Add(a); redo.Clear(); }

    static TranslateTransform Translate(FrameworkElement e)
    {
        if (e.RenderTransform is TranslateTransform t && !t.IsFrozen) return t;
        var n = new TranslateTransform(); e.RenderTransform = n; return n;
    }

    /// <summary>Moves a drawing to an offset from where it was drawn.</summary>
    void MoveTo(FrameworkElement el, double x, double y)
    {
        var t = Translate(el);
        if (el is Mosaic m) { x = Math.Round(x); y = Math.Round(y); m.At((int)x, (int)y); }
        t.X = x; t.Y = y;
        ShowSelBox();
    }

    IEnumerable<FrameworkElement> Annotations => Ink.Children.OfType<FrameworkElement>().Where(e => e != baseImg && e != editing);

    /// <summary>The drawing that a press at p takes hold of, null: a press there draws (or moves the area).</summary>
    FrameworkElement Grab(Point p)
    {
        if (tool is "area" or "select") return HitAnnotation(p, tool);
        var el = HitAnnotation(p, tool);
        if (!Mods.HasFlag(ModifierKeys.Control)) return el;
        return el != null ? null : HitAnnotation(p, "select");
    }

    FrameworkElement HitAnnotation(Point p, string withTool)
    {
        foreach (var el in Annotations.Reverse())
        {
            var grip = GripOf(el.Tag as string, withTool);
            if (grip == Grip.None && el is not Mosaic) continue;
            var b = Bounds(el);
            if (b.IsEmpty || !Rect.Inflate(b, 6 * dpi, 6 * dpi).Contains(p)) continue;
            if (Holds(el, b, p, grip)) return el;
            if (el is Mosaic && b.Contains(p)) return null; // what it hides can't be grabbed through it
        }
        return null;
    }

    bool Holds(FrameworkElement el, Rect b, Point p, Grip grip)
    {
        if (grip == Grip.None) return false;
        if (el is Shape sh && (grip == Grip.Line || el is Polyline or Path || sh.Fill == null))
        {
            var geo = sh.RenderedGeometry.Clone();
            if (el.TransformToAncestor(Ink) is Transform tr) geo.Transform = tr;
            var pen = new Pen(Brushes.Black, Math.Max(10 * dpi, sh.StrokeThickness + 8 * dpi));
            return geo.StrokeContains(pen, p) || (el is Path && geo.FillContains(p));
        }
        // The edge of a pixelated part; anywhere on the others (drawing beside a text or a number stays possible)
        if (grip == Grip.Line) return !(b.Width > 12 * dpi && b.Height > 12 * dpi && Rect.Inflate(b, -6 * dpi, -6 * dpi).Contains(p));
        return tool == "select" || b.Contains(p);
    }

    Rect Bounds(FrameworkElement el)
    {
        try
        {
            var b = VisualTreeHelper.GetDescendantBounds(el);
            if (b.IsEmpty) b = new Rect(0, 0, el.ActualWidth, el.ActualHeight);
            return el.TransformToAncestor(Ink).TransformBounds(b);
        }
        catch { return Rect.Empty; }
    }

    void Select(FrameworkElement el) { selected = el; ShowSelBox(); }

    void ShowSelBox()
    {
        if (selected == null || !Ink.Children.Contains(selected)) { selBox.Visibility = Visibility.Collapsed; return; }
        selected.UpdateLayout();
        var b = Bounds(selected);
        if (b.IsEmpty) { selBox.Visibility = Visibility.Collapsed; return; }
        selBox.StrokeThickness = dpi;
        Place(selBox, Rect.Inflate(b, 4 * dpi, 4 * dpi));
        selBox.Visibility = Visibility.Visible;
    }

    void ApplyStyleToSelected()
    {
        if (selected == null) return;
        var c = Solid(color);
        switch (selected)
        {
            case Polyline pl when (string)pl.Tag == "marker":
                pl.Stroke = Solid(Color.FromArgb(0x66, color.R, color.G, color.B)); pl.StrokeThickness = size * 3 + 8; break;
            case Polyline pl: pl.Stroke = c; pl.StrokeThickness = size; break;
            case Path pa:
                pa.Stroke = c; pa.Fill = c; pa.StrokeThickness = size;
                if ((string)pa.Tag == "arrow" && pa.Data is GeometryGroup g && g.Children.Count == 2 && g.Children[0] is LineGeometry lg && g.Children[1] is PathGeometry pg && pg.Figures.Count > 0)
                    pa.Data = ArrowGeometry(lg.StartPoint, pg.Figures[0].StartPoint, size);
                break;
            case Rectangle or Ellipse:
                var sh = (Shape)selected; sh.Stroke = c; sh.StrokeThickness = size; sh.Fill = fill ? FillBrush : null; break;
            case TextBlock tb: tb.Foreground = c; tb.FontSize = FontSizeFor(size); break;
            case Border bd when bd.Child is TextBlock t2: bd.Background = c; t2.Foreground = Solid(Contrast(color)); t2.FontSize = FontSizeFor(size); break;
        }
        Dispatcher.BeginInvoke(ShowSelBox, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    void DeleteSelected()
    {
        if (selected == null) return;
        var el = selected; int idx = Ink.Children.IndexOf(el);
        Ink.Children.Remove(el); Select(null);
        Push(new Act(() => Ink.Children.Insert(Math.Min(idx, Ink.Children.Count), el), () => Ink.Children.Remove(el)));
    }

    void ClearAll()
    {
        var all = Annotations.ToList();
        if (all.Count == 0) return;
        foreach (var e in all) Ink.Children.Remove(e);
        Select(null);
        Push(new Act(() => { foreach (var e in all) Ink.Children.Add(e); }, () => { foreach (var e in all) Ink.Children.Remove(e); }));
    }

    void DoUndo() { CommitText(); if (undo.Count == 0) return; var a = undo[^1]; undo.RemoveAt(undo.Count - 1); a.Undo(); redo.Add(a); ShowSelBox(); }
    void DoRedo() { if (redo.Count == 0) return; var a = redo[^1]; redo.RemoveAt(redo.Count - 1); a.Redo(); undo.Add(a); ShowSelBox(); }

    // ---------- Output ----------
    /// <summary>Returns the selected area with its drawings, pixel for pixel.</summary>
    public BitmapSource RenderSelection()
    {
        CommitText();
        var r = SelPx();
        bool sb = selBox.Visibility == Visibility.Visible;
        selBox.Visibility = Visibility.Collapsed;
        Ink.UpdateLayout();
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var vb = new VisualBrush(Ink) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(r.X, r.Y, r.Width, r.Height), Stretch = Stretch.Fill };
            // Rotated selection: the part of the bounding box outside the area stays transparent (PNG), black in JPEG
            // Freeform: the bounding box, transparent outside the shape
            bool clip = angle != 0 || lasso != null;
            if (lasso != null) dc.PushClip(LassoGeometry(lasso, r.X, r.Y));
            else if (angle != 0) dc.PushClip(Poly(Corners(), r.X, r.Y));
            dc.DrawRectangle(vb, null, new Rect(0, 0, r.Width, r.Height));
            if (clip) dc.Pop();
        }
        var rtb = new RenderTargetBitmap(r.Width, r.Height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        if (sb) selBox.Visibility = Visibility.Visible;
        return rtb;
    }

    public static void SaveImage(BitmapSource bmp, string path)
    {
        bool jpg = System.IO.Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg";
        // JPEG has no transparency: the parts outside a freeform / rotated selection become white (PNG keeps them transparent)
        if (jpg && bmp.Format == PixelFormats.Pbgra32) bmp = new FormatConvertedBitmap(Flatten(bmp, Colors.White), PixelFormats.Bgr24, null, 0);
        BitmapEncoder enc = jpg ? new JpegBitmapEncoder { QualityLevel = 92 } : new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    /// <summary>The image drawn on a solid background (for formats and apps without transparency).</summary>
    static BitmapSource Flatten(BitmapSource bmp, Color bg)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen()) { dc.DrawRectangle(Solid(bg), null, new Rect(0, 0, bmp.PixelWidth, bmp.PixelHeight)); dc.DrawImage(bmp, new Rect(0, 0, bmp.PixelWidth, bmp.PixelHeight)); }
        var flat = new RenderTargetBitmap(bmp.PixelWidth, bmp.PixelHeight, 96, 96, PixelFormats.Pbgra32); flat.Render(dv); flat.Freeze();
        return flat;
    }

    /// <summary>Does the image have see-through pixels (outside a freeform or rotated selection)?</summary>
    internal static bool HasTransparency(BitmapSource bmp)
    {
        if (!bmp.Format.Equals(PixelFormats.Pbgra32) && !bmp.Format.Equals(PixelFormats.Bgra32)) return false;
        int w = bmp.PixelWidth, h = bmp.PixelHeight, stride = w * 4;
        var row = new byte[stride];
        for (int y = 0; y < h; y++)
        {
            bmp.CopyPixels(new Int32Rect(0, y, w, 1), row, stride, 0);
            for (int i = 3; i < stride; i += 4) if (row[i] < 128) return true; // (blending can leave 254 here and there: not see-through)
        }
        return false;
    }

    /// <summary>
    /// Copies the image: "PNG" keeps transparency (Office, browsers, editors use it); the plain bitmap for older apps
    /// gets a white background instead of black where the image is transparent.
    /// </summary>
    internal static bool CopyToClipboard(BitmapSource bmp)
    {
        var plain = HasTransparency(bmp) ? Flatten(bmp, Colors.White) : bmp;
        for (int i = 0; i < 4; i++)
        {
            try
            {
                var data = new DataObject();
                data.SetImage(plain);
                var ms = new MemoryStream();
                var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp)); enc.Save(ms);
                data.SetData("PNG", ms);
                Clipboard.SetDataObject(data, true);
                return true;
            }
            catch { Thread.Sleep(60); }
        }
        return false;
    }

    string DefaultName => Loc.F("file.screenshot", stamp.ToString("yyyy-MM-dd HH-mm-ss"));
    string DefaultPath() => Exporter.UniquePath(App.Me?.S?.OutputDir ?? Settings.DefaultOutputDir, DefaultName, ".png");

    void CopyAndClose()
    {
        if (!HasSel) return;
        var bmp = RenderSelection();
        bool ok = CopyToClipboard(bmp);
        Close();
        NotifyLater(bmp, null, ok);
    }

    /// <summary>Saves a PNG into the recordings folder, copies it to the clipboard and closes.</summary>
    public string SaveAndClose()
    {
        if (!HasSel) return null;
        var bmp = RenderSelection();
        var path = DefaultPath();
        try { SaveImage(bmp, path); }
        catch (Exception ex) { Dialog.Show(this, Loc.T("review.saveFailed"), ex.Message); return null; }
        bool clip = CopyToClipboard(bmp);
        Log.Write("Screenshot saved: " + path);
        Close();
        NotifyLater(bmp, path, clip);
        return path;
    }

    void SaveAs()
    {
        if (!HasSel) return;
        var bmp = RenderSelection();
        var dir = App.Me?.S?.OutputDir ?? Settings.DefaultOutputDir;
        Topmost = false;
        var d = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("annot.saveAs"), Filter = Loc.T("annot.filter"),
            FileName = DefaultName, InitialDirectory = Directory.Exists(dir) ? dir : "",
        };
        bool ok = d.ShowDialog(this) == true;
        Topmost = true;
        if (!ok) return;
        try { SaveImage(bmp, d.FileName); }
        catch (Exception ex) { Dialog.Show(this, Loc.T("review.saveFailed"), ex.Message); return; }
        Close();
        NotifyLater(bmp, d.FileName, false);
    }

    /// <summary>Shows the notification once this fullscreen editor is gone (so the fullscreen check sees the real foreground app).</summary>
    static void NotifyLater(BitmapSource bmp, string path, bool copied)
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        t.Tick += (_, _) => { t.Stop(); ShotToast.Screenshot(bmp, path, copied); };
        t.Start();
    }

    void Copy_Click(object s, RoutedEventArgs e) => CopyAndClose();
    void Save_Click(object s, RoutedEventArgs e) => SaveAndClose();
    void SaveAs_Click(object s, RoutedEventArgs e) => SaveAs();
    void Undo_Click(object s, RoutedEventArgs e) => DoUndo();
    void Redo_Click(object s, RoutedEventArgs e) => DoRedo();
    void Delete_Click(object s, RoutedEventArgs e) { if (selected != null) DeleteSelected(); else ClearAll(); }
    void Close_Click(object s, RoutedEventArgs e) => Close();

    /// <summary>Ctrl switches between moving and drawing: show it before the mouse moves.</summary>
    void ModifierChanged(KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl && Ink.IsMouseOver && !drawing && !dragging && !pendingClick && selMode == SelMode.None) UpdateCursor(Mouse.GetPosition(Ink));
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e) { ModifierChanged(e); base.OnPreviewKeyUp(e); }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        ModifierChanged(e);
        if (dragging)
        {
            // Esc puts the drawing back; nothing else happens in the middle of a move
            if (e.Key == Key.Escape && selected != null) { MoveTo(selected, dragX0, dragY0); dragging = false; Ink.ReleaseMouseCapture(); if (tool != "select") Select(null); }
            e.Handled = true; return;
        }
        if (editing != null && editing.IsKeyboardFocused) { base.OnPreviewKeyDown(e); return; }
        var m = Keyboard.Modifiers;
        bool ctrl = m.HasFlag(ModifierKeys.Control), shift = m.HasFlag(ModifierKeys.Shift);
        bool h = true;
        // Before anything is selected: 1 / 2 / 3 = Area / Freeform / Full screen, F = full screen right away
        if (!ctrl && !HasSel && selMode == SelMode.None && tool == "area")
        {
            string mk = e.Key switch { Key.D1 or Key.NumPad1 => "area", Key.D2 or Key.NumPad2 => "free", Key.D3 or Key.NumPad3 or Key.F => "full", _ => null };
            if (mk != null)
            {
                SetShotMode(mk, true);
                if (mk == "full") SelectScreen(null, shift);
                e.Handled = true; base.OnPreviewKeyDown(e); return;
            }
        }
        switch (e.Key)
        {
            case Key.C when ctrl: CopyAndClose(); break;
            case Key.S when ctrl && shift: SaveAs(); break;
            case Key.S when ctrl: SaveAndClose(); break;
            case Key.A when ctrl:
                Native.GetCursorPos(out var cp);
                var mon = mons.FirstOrDefault(x => cp.X >= x.Bounds.Left && cp.X < x.Bounds.Right && cp.Y >= x.Bounds.Top && cp.Y < x.Bounds.Bottom) ?? mons[0];
                SetSelection(mon.Bounds);
                break;
            case Key.Z when ctrl && shift: DoRedo(); break;
            case Key.Z when ctrl: DoUndo(); break;
            case Key.Y when ctrl: DoRedo(); break;
            case Key.Enter: CopyAndClose(); break;
            case Key.PageUp or Key.OemOpenBrackets: if (HasSel) SetRotation(angle - (shift ? 15 : 1)); break;
            case Key.PageDown or Key.OemCloseBrackets: if (HasSel) SetRotation(angle + (shift ? 15 : 1)); break;
            case Key.D0 or Key.NumPad0 when !ctrl: if (HasSel) SetRotation(0); break;
            case Key.Delete or Key.Back: if (selected != null) DeleteSelected(); break;
            case Key.Escape: if (selected != null) Select(null); else Close(); break;
            case Key.C when !ctrl: SelectTool("area"); break;
            case Key.V when !ctrl: SelectTool("select"); break;
            case Key.A when !ctrl: SelectTool("arrow"); break;
            case Key.L when !ctrl: SelectTool("line"); break;
            case Key.R when !ctrl: SelectTool("rect"); break;
            case Key.E when !ctrl: SelectTool("ellipse"); break;
            case Key.P when !ctrl: SelectTool("pen"); break;
            case Key.M when !ctrl: SelectTool("marker"); break;
            case Key.T when !ctrl: SelectTool("text"); break;
            case Key.N when !ctrl: SelectTool("step"); break;
            case Key.B when !ctrl: SelectTool("pixel"); break;
            case Key.F when !ctrl: FillBtn.IsChecked = !(FillBtn.IsChecked == true); Fill_Click(null, null); break;
            case >= Key.D1 and <= Key.D9 when !ctrl: ((RadioButton)Swatches.Children[e.Key - Key.D1]).IsChecked = true; break;
            case Key.OemPlus or Key.Add: SizeSlider.Value = Math.Min(24, size + 1); break;
            case Key.OemMinus or Key.Subtract: SizeSlider.Value = Math.Max(1, size - 1); break;
            default: h = false; break;
        }
        if (h) e.Handled = true;
        base.OnPreviewKeyDown(e);
    }
}
