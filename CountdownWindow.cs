using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace Capture;

/// <summary>3-2-1 countdown in the middle of the screen before recording. Excluded from capture; Esc cancels.</summary>
sealed class CountdownWindow : Window
{
    readonly int seconds;
    readonly Native.RECT area;
    readonly TaskCompletionSource<bool> done = new();
    readonly Stopwatch sw = new();
    readonly TextBlock number;
    readonly Path arc;
    readonly Grid badge;
    int shown = -1;

    public Task<bool> Result => done.Task;

    public CountdownWindow(int seconds, Native.RECT monitorArea)
    {
        this.seconds = seconds; area = monitorArea;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        Topmost = true; ShowInTaskbar = false; ResizeMode = ResizeMode.NoResize;
        FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI");
        var app = Application.Current;

        const double D = 230;
        badge = new Grid { Width = D, Height = D, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, RenderTransformOrigin = new Point(0.5, 0.5) };
        badge.RenderTransform = new ScaleTransform(1, 1);
        badge.Children.Add(new Ellipse { Fill = new SolidColorBrush(Color.FromArgb(0xE6, 0x13, 0x15, 0x1A)), Effect = new DropShadowEffect { BlurRadius = 40, ShadowDepth = 0, Opacity = 0.6 } });
        badge.Children.Add(new Ellipse { Margin = new Thickness(10), Stroke = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), StrokeThickness = 6 });
        arc = new Path
        {
            Stroke = (Brush)app.FindResource("AccentGrad"), StrokeThickness = 6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        };
        badge.Children.Add(arc);
        number = new TextBlock
        {
            FontSize = 108, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -14, 0, 0),
        };
        badge.Children.Add(number);
        var sub = new TextBlock
        {
            Text = Loc.T("countdown.cancel"), FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 42),
        };
        badge.Children.Add(sub);
        var dot = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 44, 0, 0) };
        dot.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = (Brush)app.FindResource("Rec"), VerticalAlignment = VerticalAlignment.Center });
        dot.Children.Add(new TextBlock { Text = Loc.T("countdown.rec"), Margin = new Thickness(6, 0, 0, 0), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)) });
        badge.Children.Add(dot);

        // Slightly dim the whole screen (not fully transparent, so it receives clicks)
        Content = new Grid { Background = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), Children = { badge } };

        SourceInitialized += (_, _) =>
        {
            Native.ExcludeFromCapture(this);
            if (!App.Offscreen) Native.PlaceWindow(this, area);
            else { Left = -20000; Top = 0; Width = 600; Height = 400; }
        };
        Loaded += (_, _) =>
        {
            if (!App.Offscreen) Native.ForceForeground(this);
            sw.Start();
            CompositionTarget.Rendering += OnFrame;
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Finish(false); };
        MouseRightButtonUp += (_, _) => Finish(false);
        Closed += (_, _) => { CompositionTarget.Rendering -= OnFrame; done.TrySetResult(false); };
    }

    public void Cancel() => Finish(false);

    void Finish(bool ok)
    {
        if (done.Task.IsCompleted) return;
        CompositionTarget.Rendering -= OnFrame;
        done.TrySetResult(ok);
        Close();
    }

    void OnFrame(object s, EventArgs e)
    {
        double t = sw.Elapsed.TotalSeconds;
        if (t >= seconds) { Finish(true); return; }
        int left = seconds - (int)Math.Floor(t);
        double frac = t - Math.Floor(t); // fraction of the current second
        if (left != shown)
        {
            shown = left;
            number.Text = left.ToString();
            var st = (ScaleTransform)badge.RenderTransform;
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
            st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
            st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
            number.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 1, TimeSpan.FromMilliseconds(220)));
        }
        arc.Data = Arc(115, 115, 105, 1 - frac);
    }

    /// <summary>Clockwise arc starting at the top, showing the remaining fraction.</summary>
    static Geometry Arc(double cx, double cy, double r, double portion)
    {
        portion = Math.Clamp(portion, 0.0001, 0.9999);
        double a0 = -Math.PI / 2, a1 = a0 + portion * 2 * Math.PI;
        var p0 = new Point(cx + r * Math.Cos(a0), cy + r * Math.Sin(a0));
        var p1 = new Point(cx + r * Math.Cos(a1), cy + r * Math.Sin(a1));
        var fig = new PathFigure { StartPoint = p0, IsClosed = false };
        fig.Segments.Add(new ArcSegment(p1, new Size(r, r), 0, portion > 0.5, SweepDirection.Clockwise, true));
        var g = new PathGeometry(); g.Figures.Add(fig); g.Freeze();
        return g;
    }

    /// <summary>Shows the countdown; true when it completes, false when cancelled.</summary>
    public static async Task<bool> Run(int seconds, Native.RECT monitorArea, Action<CountdownWindow> onCreated = null)
    {
        var w = new CountdownWindow(seconds, monitorArea);
        onCreated?.Invoke(w);
        w.Show();
        var ok = await w.Result;
        await Task.Delay(120); // let the window disappear so it is not in the first frame
        return ok;
    }
}
