global using static Capture.ShotMath;
#if MAC
using Avalonia;
#else
using System.Windows;
#endif

namespace Capture;

/// <summary>Where a drawing can be taken hold of to move it.</summary>
enum Grip { None, Line, Body }

/// <summary>Geometry of the screenshot editor, shared by both systems: rotation, 45° snapping and the clean freeform outline.</summary>
static class ShotMath
{
    internal static double Dist(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>
    /// Where a drawing (arrow, line, rect, ellipse, pen, marker, text, step, pixel) can be grabbed while a tool is active. Drawing goes
    /// first: with a drawing tool only the line or the edge of a drawing holds it, so new shapes can start inside it; the small ones
    /// (text, number) are held anywhere. Pen and highlighter write over their own strokes, as in handwriting. The area tool only moves
    /// the area. Ctrl (⌘) turns it round, see the editors.
    /// </summary>
    internal static Grip GripOf(string drawing, string tool) => tool switch
    {
        "area" => Grip.None,
        "select" => Grip.Body,
        "pen" or "marker" when drawing is "pen" or "marker" => Grip.None,
        "pixel" when drawing == "pixel" => Grip.Body,
        _ => drawing is "text" or "step" ? Grip.Body : Grip.Line,
    };

    /// <summary>p turned around c (degrees, clockwise on screen).</summary>
    internal static Point Rot(Point p, Point c, double deg)
    {
        double r = deg * Math.PI / 180, cs = Math.Cos(r), sn = Math.Sin(r);
        double x = p.X - c.X, y = p.Y - c.Y;
        return new Point(c.X + x * cs - y * sn, c.Y + x * sn + y * cs);
    }

    /// <summary>
    /// A freehand outline made clean: where the end of the stroke crosses its beginning, the shape is closed there and the
    /// lead-in and the overshoot are dropped (a circle drawn "a bit past the start" has no tail inside). Hand jitter is
    /// removed and the corners are rounded slightly, so the edge looks drawn on purpose.
    /// </summary>
    internal static List<Point> CleanLasso(List<Point> pts, double px)
    {
        if (pts.Count < 4) return pts;
        var p = pts;
        // 1) close at the last crossing of the end with the beginning
        int n = p.Count;
        bool cut = false;
        for (int j = n - 2; j >= n / 2 && !cut; j--)
            for (int i = 0; i < Math.Min(j - 1, n / 2); i++)
                if (Cross(p[i], p[i + 1], p[j], p[j + 1], out var x))
                {
                    var q = new List<Point> { x };
                    q.AddRange(p.GetRange(i + 1, j - i));
                    if (q.Count >= 3) { p = q; cut = true; }
                    break;
                }
        // 1b) no crossing but the end passes close to the beginning (a near miss, or a lead-in that started inside):
        //     close between the two closest points, so the closing line doesn't cut a notch into the shape
        if (!cut && n >= 16)
        {
            var b = BoundsOf(p);
            double best = Math.Max(24 * px, 0.08 * Math.Sqrt(b.Width * b.Width + b.Height * b.Height));
            int bi = -1, bj = -1;
            for (int i = 0; i < n / 4; i++)
                for (int j = n - 1; j >= n * 3 / 4; j--)
                {
                    double d = Dist(p[i], p[j]);
                    if (d < best) { best = d; bi = i; bj = j; }
                }
            if (bi >= 0 && bj - bi >= 3) p = p.GetRange(bi, bj - bi + 1);
        }
        // 2) less jitter (Ramer-Douglas-Peucker), 3) slightly rounded corners (Chaikin, closed)
        p = Simplify(p, 0.7 * px);
        if (p.Count < 3) return pts;
        for (int k = 0; k < 2; k++)
        {
            var r = new List<Point>(p.Count * 2);
            for (int i = 0; i < p.Count; i++)
            {
                Point a = p[i], b = p[(i + 1) % p.Count];
                r.Add(new Point(a.X * 0.75 + b.X * 0.25, a.Y * 0.75 + b.Y * 0.25));
                r.Add(new Point(a.X * 0.25 + b.X * 0.75, a.Y * 0.25 + b.Y * 0.75));
            }
            p = r;
        }
        return p;
    }

    internal static bool Cross(Point a, Point b, Point c, Point d, out Point x)
    {
        x = default;
        double rx = b.X - a.X, ry = b.Y - a.Y, sx = d.X - c.X, sy = d.Y - c.Y;
        double den = rx * sy - ry * sx;
        if (Math.Abs(den) < 1e-9) return false;
        double t = ((c.X - a.X) * sy - (c.Y - a.Y) * sx) / den, u = ((c.X - a.X) * ry - (c.Y - a.Y) * rx) / den;
        if (t < 0 || t > 1 || u < 0 || u > 1) return false;
        x = new Point(a.X + t * rx, a.Y + t * ry);
        return true;
    }

    static List<Point> Simplify(List<Point> pts, double eps)
    {
        var keep = new bool[pts.Count]; keep[0] = keep[^1] = true;
        var stack = new Stack<(int, int)>(); stack.Push((0, pts.Count - 1));
        while (stack.Count > 0)
        {
            var (a, b) = stack.Pop();
            double best = 0; int idx = -1;
            for (int i = a + 1; i < b; i++)
            {
                double dd = SegDist(pts[i], pts[a], pts[b]);
                if (dd > best) { best = dd; idx = i; }
            }
            if (idx >= 0 && best > eps) { keep[idx] = true; stack.Push((a, idx)); stack.Push((idx, b)); }
        }
        var r = new List<Point>();
        for (int i = 0; i < pts.Count; i++) if (keep[i]) r.Add(pts[i]);
        return r;
    }

    static double SegDist(Point p, Point a, Point b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
        if (l2 < 1e-9) return Dist(p, a);
        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / l2, 0, 1);
        return Dist(p, new Point(a.X + t * dx, a.Y + t * dy));
    }

    internal static Rect BoundsOf(List<Point> pts)
    {
        double l = pts.Min(q => q.X), t = pts.Min(q => q.Y), r = pts.Max(q => q.X), b = pts.Max(q => q.Y);
        return new Rect(l, t, r - l, b - t);
    }

    /// <summary>The end point turned to the nearest 45° around a.</summary>
    internal static Point Snap45(Point a, Point b)
    {
        double ang = Math.Round(Math.Atan2(b.Y - a.Y, b.X - a.X) / (Math.PI / 4)) * (Math.PI / 4), len = Dist(a, b);
        return new Point(a.X + Math.Cos(ang) * len, a.Y + Math.Sin(ang) * len);
    }
}
