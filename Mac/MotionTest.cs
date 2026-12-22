#if LOCAL_TESTS
using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Capture;

/// <summary>
/// Tests only: a picture that changes 60 times a second and says which one it is, as 14 black and white fields and the same inverted
/// below. The number is the time (1/60 s), so a recording of it shows what is missing, late or in the wrong order.
/// </summary>
sealed class MovingPicture : Control
{
    public const int Wide = 620, High = 160, Bits = 14, Cell = 40, Edge = 20;
    /// <summary>Seconds of the Mac's own clock (mach_absolute_time), the one ScreenCaptureKit and the engine's report use.</summary>
    public static double Clock => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    /// <summary>When picture 0 was due.</summary>
    public readonly double Start = Clock;
    int number = -1;
    /// <summary>The numbers that were really drawn.</summary>
    public readonly List<int> Drawn = [];

    public MovingPicture() { Width = Wide; Height = High; }
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Next); }

    void Next(TimeSpan _)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        InvalidateVisual(); top.RequestAnimationFrame(Next);
    }

    public override void Render(DrawingContext g)
    {
        int now = (int)((Clock - Start) * 60) % (1 << Bits);
        if (now != number) { number = now; Drawn.Add(now); }
        g.FillRectangle(Brushes.Gray, new Rect(0, 0, Wide, High));
        for (int i = 0; i < Bits; i++)
        {
            bool on = (now >> i & 1) != 0;
            g.FillRectangle(on ? Brushes.White : Brushes.Black, new Rect(Edge + i * Cell, 10, Cell, 40));
            g.FillRectangle(on ? Brushes.Black : Brushes.White, new Rect(Edge + i * Cell, 50, Cell, 40));
        }
        g.FillRectangle(new SolidColorBrush(Color.FromRgb(230, 51, 64)), new Rect(20, 100, 200, 50));
        g.FillRectangle(new SolidColorBrush(Color.FromRgb(51, 102, 230)), new Rect(240, 100, 200, 50));
        g.FillRectangle(Brushes.White, new Rect(460 + now * 3 % 120, 100, 20, 50));
    }
}

static partial class MacTests
{
    /// <summary>
    /// --motiontest=folder --helper=capture-helper: the real engine records the display while a window with MovingPicture is on it. Only on
    /// a rented Mac (CI=true): it records the whole screen. Elsewhere the window is drawn without a screen, to test the test.
    /// </summary>
    static void Motion(string dir, string helper)
    {
        Directory.CreateDirectory(dir); bool mac = OperatingSystem.IsMacOS();
        if (mac && Environment.GetEnvironmentVariable("CI") != "true") { Check("motion test: only on a Mac without a user (CI=true), it records the screen", false); return; }
        if (mac) { MacNative.TestDisplays = null; MacNative.TestMouse = null; Engine.TestHelper = (helper, ""); }
        var builder = mac ? Program.Build() : AppBuilder.Configure<App>().UseSkia().UseHarfBuzz().WithAppFont().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
        bool ended = false;
        builder.Start((a, _) =>
        {
            var end = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            Dispatcher.UIThread.Post(async () => { try { await Motions(dir, mac); ended = true; } catch (Exception e) { Check("no exception", false, e); } finally { end.Cancel(); } });
            a.Run(end.Token);
        }, []);
        Check("motion test ran to its end", ended);
    }

    static async Task Motions(string dir, bool mac)
    {
        if (mac)
        {
            // the only case that is not a failure: without the permission nothing can be recorded
            var may = await Engine.Call("permissions"); Console.WriteLine("INFO  permissions: " + may.GetRawText());
            if (!Engine.Flag(may, "screen")) { Console.WriteLine("::warning::Motion test skipped: macOS did not allow screen recording on this machine"); return; }
        }
        var picture = new MovingPicture();
        var w = new Window { Width = MovingPicture.Wide, Height = MovingPicture.High, WindowDecorations = WindowDecorations.None, CanResize = false, Topmost = true, ShowInTaskbar = false, Content = picture, WindowStartupLocation = WindowStartupLocation.Manual };
        var display = MacNative.Displays()[0];
        w.Position = new PixelPoint(40, (int)(display.Bounds.Height * 0.6)); w.Show(); if (mac) w.Activate();
        bool good = false;
        for (int n = 1; n <= 3 && !good; n++)
        {
            var sub = Path.Combine(dir, "try-" + n); if (Directory.Exists(sub)) Directory.Delete(sub, true); Directory.CreateDirectory(sub);
            await Task.Delay(mac ? 3000 : 200);
            var info = mac ? await RecordScreen(sub, w, display) : await RecordWindow(sub, w);
            info["drawn"] = picture.Drawn.ToArray(); info["start"] = picture.Start;
            await File.WriteAllTextAsync(Path.Combine(sub, "motion.json"), JsonSerializer.Serialize(info));
            good = await Task.Run(() => CheckMotion(sub, "try " + n));
        }
        Check("real recording: usable, every second moves", good);
        w.Close();
    }

    static async Task<Dictionary<string, object>> RecordScreen(string dir, Window w, MacDisplay display)
    {
        var clock = Stopwatch.StartNew();
        var o = await Engine.Call("start", new() { ["source"] = "display", ["displays"] = Array.Empty<int>(), ["fps"] = 30, ["kbps"] = 16000, ["cursor"] = true, ["sys"] = true, ["mic"] = false, ["dir"] = dir, ["pid"] = 0 }, 60000);
        double begun = clock.Elapsed.TotalSeconds;
        await Task.Delay(8000);
        double wall = clock.Elapsed.TotalSeconds; var stop = await Engine.Call("stop", null, 120000); Console.WriteLine("INFO  " + stop.GetRawText());
        // the place of the window in the video
        var at = w.PointToScreen(default); double k = Engine.Number(o, "width") / display.Bounds.Width;
        return new() { ["fps"] = 30, ["least"] = wall - begun, ["most"] = wall, ["duration"] = Engine.Number(stop, "duration"), ["scale"] = k, ["x"] = (at.X - display.Bounds.X) * k, ["y"] = (at.Y - display.Bounds.Y) * k,
            ["hardware"] = stop.TryGetProperty("report", out var r) && Engine.Flag(r, "hardware"), ["origin"] = Engine.Number(r, "origin"), ["finishMs"] = Engine.Number(r, "finishMs"), ["waitingMost"] = Engine.Number(r, "waitingMost") };
    }

    /// <summary>Without a screen: takes the pictures of the window itself, 30 a second.</summary>
    static async Task<Dictionary<string, object>> RecordWindow(string dir, Window w)
    {
        const int fps = 30, slots = 121; double origin; var raw = Path.Combine(dir, "raw");
        using (var file = File.Create(raw))
        {
            origin = MovingPicture.Clock; var bytes = new byte[MovingPicture.Wide * MovingPicture.High * 4];
            for (int i = 0; i < slots; )
            {
                while (MovingPicture.Clock - origin < i / (double)fps) await Task.Delay(1);
                using var b = w.CaptureRenderedFrame(); using var l = b.Lock();
                for (int y = 0; y < MovingPicture.High; y++) System.Runtime.InteropServices.Marshal.Copy(l.Address + y * l.RowBytes, bytes, y * MovingPicture.Wide * 4, MovingPicture.Wide * 4);
                if (l.Format == PixelFormat.Rgba8888) for (int p = 0; p < bytes.Length; p += 4) (bytes[p], bytes[p + 2]) = (bytes[p + 2], bytes[p]);
                // a picture that took longer also fills the places that passed meanwhile
                do file.Write(bytes); while (++i < slots && i < (int)((MovingPicture.Clock - origin) * fps));
            }
        }
        await Ff.RunAsync($"-y -f rawvideo -pix_fmt bgra -s {MovingPicture.Wide}x{MovingPicture.High} -r {fps} -i {Ff.Q(raw)} -vf \"scale=out_color_matrix=bt709:out_range=tv,format=yuv420p,setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709\" -c:v libx264 -preset ultrafast -bf 0 {Ff.Q(Path.Combine(dir, "video.mov"))}");
        File.Delete(raw); double len = slots / (double)fps;
        return new() { ["fps"] = fps, ["least"] = len, ["most"] = len, ["duration"] = len, ["scale"] = 1.0, ["x"] = 0.0, ["y"] = 0.0, ["origin"] = origin, ["hardware"] = false };
    }

    /// <summary>
    /// Reads the numbers back from the video. Order, time, length and colours must be right in every try; false if there were too few
    /// different pictures or it stood still: another try may show that the machine was only busy.
    /// </summary>
    static bool CheckMotion(string dir, string name)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "motion.json"))); var o = doc.RootElement; double N(string k) => Engine.Number(o, k);
        int fps = (int)N("fps"); double scale = N("scale"); var v = Path.Combine(dir, "video.mov");
        int width = (int)(MovingPicture.Wide * scale) / 2 * 2, height = (int)(MovingPicture.High * scale) / 2 * 2; string crop = $"crop={width}:{height}:{(int)Math.Round(N("x"))}:{(int)Math.Round(N("y"))}:exact=1";
        double len = Ff.ProbeDuration(v);
        Check(name + ": as long as it really took", Math.Abs(len - N("duration")) < 0.002 && len > N("least") - 0.1 && len < N("most") + 0.1, $"{len:0.000} s, between {N("least"):0.000} and {N("most"):0.000}");
        var marks = Probe(v, "-show_entries stream=color_range,color_space,color_transfer,color_primaries"); Check(name + ": marked as BT.709, video range", marks == "tv,bt709,bt709,bt709", marks);

        var at = Probe(v, "-show_entries packet=pts_time").Split('\n').Select(l => l.Trim().Trim(',')).Where(l => l != "").Select(l => (int)Math.Round(double.Parse(l, System.Globalization.CultureInfo.InvariantCulture) * fps)).ToList();
        var all = Raw($"-i {Ff.Q(v)} -vf \"{crop},format=gray\" -fps_mode passthrough -f rawvideo -"); int size = width * height, count = all.Length / size;
        var numbers = new List<int>();
        for (int k = 0; k < count; k++)
        {
            double Light(double x, double y) { int sum = 0, n = 0; for (int j = -6; j <= 6; j += 2) for (int i = -6; i <= 6; i += 2) { sum += all[k * size + (int)((y + j) * scale) * width + (int)((x + i) * scale)]; n++; } return sum / (double)n; }
            int value = 0; bool clear = true;
            for (int b = 0; b < MovingPicture.Bits; b++)
            {
                double x = MovingPicture.Edge + (b + 0.5) * MovingPicture.Cell, up = Light(x, 30), down = Light(x, 70);
                if (Math.Abs(up - down) < 100) clear = false; else if (up > down) value |= 1 << b;
            }
            numbers.Add(clear ? value : -1);
        }
        int unread = numbers.Count(n => n < 0); Check(name + ": every picture can be read", count == at.Count && count > 1 && unread == 0, $"{count} pictures, {unread} not readable");
        if (count != at.Count || count < 2 || unread > 0) return false;
        Check(name + ": right order", numbers.Zip(numbers.Skip(1), (a, b) => b >= a).All(x => x));

        // the number says when the picture was drawn, on the same clock as the video: it can't be in a place before that, and shouldn't be much later
        var late = numbers.Select((n, k) => N("origin") + (at[k] + 1.0) / fps - (N("start") + n / 60.0)).ToList(); double early = -late.Min() * 1000, behind = late.Max() * 1000;
        Check(name + ": no picture comes too early", early < 35, $"between {late.Min() * 1000:0} and {behind:0} ms after it was drawn");

        // different pictures in every full second, and the longest time without a new one; the window itself may have been slower than the recording
        int seconds = (at[^1] + 1) / fps; var fresh = new int[seconds + 1]; var drawn = new int[seconds + 1]; int still = 0, since = 0, pause = 0;
        for (int k = 0; k < count; k++) if (k == 0 || numbers[k] != numbers[k - 1]) { fresh[Math.Min(seconds, at[k] / fps)]++; still = Math.Max(still, at[k] - since); since = at[k]; }
        still = Math.Max(still, at[^1] - since);
        var window = o.GetProperty("drawn").EnumerateArray().Select(x => x.GetInt32()).Where(n => n >= numbers[0] && n <= numbers[^1]).ToList();
        foreach (var n in window) drawn[Math.Min(seconds, (int)((n - numbers[0]) / 60.0))]++;
        pause = window.Zip(window.Skip(1), (a, b) => b - a).DefaultIfEmpty(60).Max();
        bool hard = Engine.Flag(o, "hardware"); int wanted = hard ? fps * 9 / 10 : 10, moved = drawn.Take(seconds).Min(), need = Math.Min(wanted, moved * 8 / 10);
        double freeze = still * 1000.0 / fps, allowed = 400 + pause * 1000 / 60.0;
        bool good = moved >= 10 && fresh.Take(seconds).Min() >= need && freeze <= allowed && behind <= allowed;
        Console.WriteLine($"INFO  {name}: {(good ? "enough" : "NOT enough")}: {string.Join(", ", fresh.Take(seconds))} different pictures in the seconds ({need} needed, {(hard ? "hardware" : "software")} encoder); the window drew {string.Join(", ", drawn.Take(seconds))} (10 needed); longest freeze {freeze:0} ms, latest picture {behind:0} ms behind ({allowed:0} allowed, the window paused {pause * 1000 / 60} ms); up to {N("waitingMost")} pictures waited, {N("finishMs")} ms to write the rest");

        var rgb = Raw($"-ss 2 -i {Ff.Q(v)} -vf \"{crop},format=rgb24\" -frames:v 1 -f rawvideo -");
        (int r, int g, int b) Colour(double x, double y) { int p = ((int)(y * scale) * width + (int)(x * scale)) * 3; return rgb.Length == size * 3 ? (rgb[p], rgb[p + 1], rgb[p + 2]) : default; }
        bool Near((int r, int g, int b) c, int r, int g, int b) => Math.Abs(c.r - r) <= 16 && Math.Abs(c.g - g) <= 16 && Math.Abs(c.b - b) <= 16;
        var red = Colour(120, 125); var blue = Colour(340, 125); Check(name + ": colours as on the screen", Near(red, 230, 51, 64) && Near(blue, 51, 102, 230), $"red {red}, blue {blue}");
        Ff.RunAsync($"-y -ss 2 -i {Ff.Q(v)} -frames:v 1 -update 1 {Ff.Q(Path.Combine(dir, "picture.png"))}").Wait();
        return good;
    }
}
#endif
