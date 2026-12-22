using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Capture;

/// <summary>One drawing on a screenshot. Coordinates are picture pixels; Offset is how far it was moved.</summary>
abstract class Mark
{
    public Vector Offset;
    /// <summary>Picture pixels per point (2 on a Retina display): the same size looks the same on every display.</summary>
    public double K = 1;
    public Color Color;
    public double Size;
    public bool Fill;

    protected abstract void Draw(DrawingContext dc);
    protected abstract Rect Box { get; }
    protected virtual bool HitCore(Point p) => Box.Inflate(6 * K).Contains(p);

    public void Render(DrawingContext dc) { using (dc.PushTransform(Matrix.CreateTranslation(Offset))) Draw(dc); }
    public Rect Bounds => Box.Translate(Offset);
    public bool Hit(Point p) => HitCore(new Point(p.X - Offset.X, p.Y - Offset.Y));
    /// <summary>Colour, thickness and fill of a selected drawing were changed.</summary>
    public virtual void Restyle(Color c, double size, bool fill) { Color = c; Size = size; Fill = fill; }

    protected IBrush Ink => new SolidColorBrush(Color);
    protected double Width => Size * K;
    protected IPen Pen => new Pen(Ink, Width, null, PenLineCap.Round, PenLineJoin.Round);
    protected IBrush Translucent => Fill ? new SolidColorBrush(Color, 1.0 / 3) : null;
    public static Color Contrast(Color c) => c.R * 0.299 + c.G * 0.587 + c.B * 0.114 > 150 ? Color.FromRgb(0x11, 0x12, 0x15) : Colors.White;
    public static double FontSizeFor(double s) => 12 + s * 2.5;
    public static FormattedText Text(string t, double size, FontWeight w, Color c) => new(t, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, w), size, new SolidColorBrush(c));
}

sealed class LineMark : Mark
{
    public Point A, B; public bool Arrow;

    Geometry Shape()
    {
        double len = Dist(A, B);
        var g = new StreamGeometry();
        using var s = g.Open();
        if (!Arrow || len < 1) { s.BeginFigure(A, false); s.LineTo(B); s.EndFigure(false); return g; }
        double vx = (B.X - A.X) / len, vy = (B.Y - A.Y) / len, head = Math.Min(len * 0.6, Math.Max(12, Size * 4.2) * K), half = head * 0.48;
        Point Back(double d, double side = 0) => new(B.X - vx * d - vy * side, B.Y - vy * d + vx * side);
        s.BeginFigure(A, false); s.LineTo(Back(head * 0.6)); s.EndFigure(false);
        s.BeginFigure(B, true); s.LineTo(Back(head, half)); s.LineTo(Back(head * 0.78)); s.LineTo(Back(head, -half)); s.EndFigure(true);
        return g;
    }

    protected override void Draw(DrawingContext dc) => dc.DrawGeometry(Arrow ? Ink : null, Pen, Shape());
    protected override Rect Box => Shape().GetRenderBounds(Pen);
    protected override bool HitCore(Point p) { var g = Shape(); return g.StrokeContains(new Pen(Brushes.Black, Math.Max(10, Size + 8) * K), p) || Arrow && g.FillContains(p); }
}

sealed class BoxMark : Mark
{
    public Rect Area; public bool Ellipse;
    // like on Windows the line lies inside the dragged rectangle
    Rect Inner => Area.Width > Width && Area.Height > Width ? Area.Deflate(Width / 2) : Area;

    protected override void Draw(DrawingContext dc)
    {
        var r = Inner; double round = Math.Min(6, Size * 0.6) * K;
        if (Ellipse) dc.DrawEllipse(Translucent, Pen, r); else dc.DrawRectangle(Translucent, Pen, r, round, round);
    }
    protected override Rect Box => Area;
    protected override bool HitCore(Point p)
    {
        if (Fill) return base.HitCore(p);
        Geometry g = Ellipse ? new EllipseGeometry(Inner) : new RectangleGeometry(Inner);
        return g.StrokeContains(new Pen(Brushes.Black, Math.Max(10, Size + 8) * K), p);
    }
}

/// <summary>Pen and highlighter.</summary>
sealed class StrokeMark : Mark
{
    public readonly List<Point> Points = new(); public bool Marker;
    IPen Line => Marker ? new Pen(new SolidColorBrush(Color, 0.4), (Size * 3 + 8) * K, null, PenLineCap.Square, PenLineJoin.Round) : Pen;

    Geometry Shape()
    {
        var g = new StreamGeometry();
        using var s = g.Open();
        s.BeginFigure(Points[0], false);
        // a single click leaves a dot
        if (Points.Count == 1) s.LineTo(new Point(Points[0].X + 0.1, Points[0].Y)); else foreach (var p in Points.Skip(1)) s.LineTo(p);
        s.EndFigure(false);
        return g;
    }
    protected override void Draw(DrawingContext dc) => dc.DrawGeometry(null, Line, Shape());
    protected override Rect Box => Shape().GetRenderBounds(Line);
    protected override bool HitCore(Point p) => Shape().StrokeContains(new Pen(Brushes.Black, Line.Thickness + 8 * K), p);
}

sealed class TextMark : Mark
{
    public Point At; public string Value;
    Thickness Pad => new(4 * K, 2 * K);
    FormattedText Glyphs(Color c) => Text(Value, FontSizeFor(Size) * K, FontWeight.SemiBold, c);
    protected override Rect Box { get { var t = Glyphs(Color); return new Rect(At, new Size(t.WidthIncludingTrailingWhitespace, t.Height)).Inflate(Pad).Translate(new Vector(Pad.Left, Pad.Top)); } }

    protected override void Draw(DrawingContext dc)
    {
        var at = new Point(At.X + Pad.Left, At.Y + Pad.Top);
        if (Fill)
        {
            double round = Math.Min(8, FontSizeFor(Size) * 0.3) * K;
            dc.DrawRectangle(Ink, null, Box, round, round);
            dc.DrawText(Glyphs(Contrast(Color)), at);
            return;
        }
        // a soft shadow in the opposite tone keeps the letters readable on any background
        var shade = Contrast(Color) == Colors.White ? Colors.Black : Colors.White;
        foreach (var (dx, dy, a) in new[] { (0.0, 1.0, 0.35), (1.0, 1.0, 0.25), (-1.0, 1.0, 0.2), (0.0, 2.0, 0.2) })
            using (dc.PushOpacity(a)) dc.DrawText(Glyphs(shade), new Point(at.X + dx * K, at.Y + dy * K));
        dc.DrawText(Glyphs(Color), at);
    }
}

/// <summary>1, 2, 3… in a circle.</summary>
sealed class StepMark : Mark
{
    public Point At; public int Number;
    double D => (22 + Size * 2.4) * K;
    protected override Rect Box => new(At.X - D / 2, At.Y - D / 2, D, D);
    protected override void Draw(DrawingContext dc)
    {
        double w = Math.Max(1.5 * K, D / 14);
        dc.DrawRectangle(Ink, null, new RoundedRect(Box, D / 2), new BoxShadows(new BoxShadow { OffsetY = K, Blur = 6 * K, Color = Color.FromArgb(0x73, 0, 0, 0) }));
        dc.DrawEllipse(Ink, new Pen(Brushes.White, w), Box.Deflate(w / 2));
        var t = Text(Number.ToString(), D * 0.5, FontWeight.Bold, Contrast(Color));
        dc.DrawText(t, new Point(At.X - t.Width / 2, At.Y - t.Height / 2));
    }
}

/// <summary>Hides what is below with big squares.</summary>
sealed class PixelMark : Mark
{
    readonly Rect area; readonly Bitmap small;
    public PixelMark(Bitmap picture, Rect r, double size, double k)
    {
        int pw = picture.PixelSize.Width, ph = picture.PixelSize.Height;
        int x = Math.Clamp((int)Math.Floor(r.X), 0, pw - 1), y = Math.Clamp((int)Math.Floor(r.Y), 0, ph - 1);
        int w = Math.Max(1, Math.Min(pw - x, (int)Math.Ceiling(r.Width))), h = Math.Max(1, Math.Min(ph - y, (int)Math.Ceiling(r.Height)));
        area = new Rect(x, y, w, h);
        double block = Math.Max(4, size * 2) * k;
        var px = new PixelSize(Math.Max(1, (int)Math.Round(w / block)), Math.Max(1, (int)Math.Round(h / block)));
        var rt = new RenderTargetBitmap(px);
        using (var dc = rt.CreateDrawingContext())
        using (dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.MediumQuality }))
            dc.DrawImage(picture, area, new Rect(0, 0, px.Width, px.Height));
        small = rt;
    }
    public override void Restyle(Color c, double size, bool fill) { }
    protected override Rect Box => area;
    protected override void Draw(DrawingContext dc)
    {
        using (dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None })) dc.DrawImage(small, area);
    }
}

/// <summary>A tool icon drawn on an 18 × 18 grid in the colour of the button around it.</summary>
sealed class LineIcon : Avalonia.Controls.Control
{
    readonly Geometry geo; readonly bool filled; readonly double thick;
    public LineIcon(string data, bool filled = false, double thick = 1.6) { geo = Geometry.Parse(data); this.filled = filled; this.thick = thick; Width = Height = 18; VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center; }
    static LineIcon() => AffectsRender<LineIcon>(Avalonia.Controls.Documents.TextElement.ForegroundProperty);
    public override void Render(DrawingContext dc)
    {
        var b = Avalonia.Controls.Documents.TextElement.GetForeground(this) ?? Brushes.White;
        dc.DrawGeometry(filled ? b : null, new Pen(b, thick, null, PenLineCap.Round, PenLineJoin.Round), geo);
    }
}
