#if LOCAL_TESTS
using System.Diagnostics;
using System.Text.Json;

namespace Capture;

/// <summary>
/// Tests only: a stand-in for capture-helper that speaks the same protocol (Engine/PROTOCOL.md) with generated pictures and sound,
/// so nothing of the real screen or microphone is ever recorded. Started as "Capture --fakehelper". The environment variable
/// CAPTURE_FAKE changes its behaviour: noscreen, nomic, askmic, slow, crash (dies 1 s after a start), overload (the Mac can't keep up), stopped (macOS ends the capture).
/// </summary>
static class FakeHelper
{
    static readonly object Gate = new();
    static void Send(object o) { lock (Gate) { Console.Out.Write(JsonSerializer.Serialize(o) + "\n"); Console.Out.Flush(); } }

    /// <summary>A made-up desktop: gradient, a window with text lines, three coloured cards.</summary>
    static byte[] Desktop(int w, int h, bool second)
    {
        var b = new byte[w * h * 4];
        void Fill(double x, double y, double ww, double hh, uint rgb)
        {
            for (int j = (int)y; j < Math.Min(h, (int)(y + hh)); j++) for (int i = (int)x; i < Math.Min(w, (int)(x + ww)); i++) { int p = (j * w + i) * 4; b[p] = (byte)rgb; b[p + 1] = (byte)(rgb >> 8); b[p + 2] = (byte)(rgb >> 16); b[p + 3] = 255; }
        }
        for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++) { double t = (i / (double)w + j / (double)h) / 2; int p = (j * w + i) * 4; b[p] = (byte)(0x4A + t * 0x24); b[p + 1] = (byte)(0x32 + t * (second ? 0x50 : 0x08)); b[p + 2] = (byte)(0x24 + t * 0x37); b[p + 3] = 255; }
        double X = w * 0.12, Y = h * 0.16, W = w * 0.76, H = h * 0.68;
        Fill(X, Y, W, H, 0xF4F1EA); Fill(X, Y, W, h * 0.04, 0x2B2F38);
        for (int i = 0; i < 4; i++) Fill(X + W * 0.05, Y + H * (0.13 + i * 0.07), W * (0.62 - i * 0.07), H * 0.034, 0xD3CEC2);
        uint[] c = [0x7B6CFF, 0x3DDC97, 0xFFB547];
        for (int i = 0; i < 3; i++) Fill(X + W * (0.05 + i * 0.31), Y + H * 0.52, W * 0.27, H * 0.38, c[i]);
        return b;
    }

    public static int Run()
    {
        var utf8 = new System.Text.UTF8Encoding(false);
        Console.InputEncoding = utf8; Console.OutputEncoding = utf8;
        string mode = Environment.GetEnvironmentVariable("CAPTURE_FAKE") ?? "";
        JsonElement started = default; var clock = new Stopwatch(); string line;
        while ((line = Console.In.ReadLine()) != null)
        {
            JsonElement r; using (var doc = JsonDocument.Parse(line)) r = doc.RootElement.Clone();
            int id = r.GetProperty("id").GetInt32(); string cmd = Engine.Text(r, "cmd");
            void No(string code, string message) => Send(new { id, ok = false, code, message });
            bool screen = mode != "noscreen"; string mic = mode == "nomic" ? "denied" : mode == "askmic" ? "ask" : "granted";
            switch (cmd)
            {
                case "permissions": Send(new { id, ok = true, screen, mic }); break;
                case "askScreen": Send(new { id, ok = true, screen }); break;
                case "askMic": if (mode == "askmic") mode = ""; Send(new { id, ok = true, screen, mic = mode == "nomic" ? "denied" : "granted" }); break;
                case "mics": Send(new { id, ok = true, mics = new[] { new { id = "built-in", name = "MacBook Pro Microphone" }, new { id = "usb", name = "Yeti Stereo Microphone" } } }); break;
                case "windows":
                    if (!screen) { No("noScreenPermission", "off"); break; }
                    Send(new { id, ok = true, windows = new[] { new { id = 101, app = "Safari", title = "Örnek sayfa: Ğ ü ş \"tırnak\"", x = 100, y = 80, w = 900, h = 640 }, new { id = 102, app = "Notes", title = "", x = 300, y = 200, w = 600, h = 500 } } }); break;
                case "shot":
                    if (!screen) { No("noScreenPermission", "off"); break; }
                    var images = MacTests.FakeDisplays.Select(d =>
                    {
                        var file = Path.Combine(Engine.Text(r, "dir"), $"display-{d.Id}.bgra"); File.WriteAllBytes(file, Desktop(d.PixelW, d.PixelH, d.Index > 0));
                        return new { display = d.Id, file, width = d.PixelW, height = d.PixelH, x = d.Bounds.X, y = d.Bounds.Y, w = d.Bounds.Width, h = d.Bounds.Height };
                    }).ToList();
                    Send(new { id, ok = true, images }); break;
                case "start":
                    if (!screen && Engine.Text(r, "source") != "audio") { No("noScreenPermission", "off"); break; }
                    if (Engine.Text(r, "source") == "window" && Engine.Number(r, "window") == 999) { No("noWindow", "gone"); break; }
                    started = r; clock.Restart();
                    if (mode == "slow") Thread.Sleep(1500);
                    var (w, h) = Size(r); var warnings = new List<object>(); bool m = Engine.Flag(r, "mic"), s = Engine.Flag(r, "sys");
                    if (m && mode == "nomic") { m = false; warnings.Add(new { what = "mic", code = "noMicPermission", message = "off" }); }
                    if (s && !screen) { s = false; warnings.Add(new { what = "sys", code = "noScreenPermission", message = "off" }); }
                    Send(new { id, ok = true, width = w, height = h, mic = m, sys = s, hidden = true, delays = new { mic = -0.2, sys = 0.1 }, warnings });
                    if (mode == "stopped") _ = Task.Run(async () => { await Task.Delay(1500); Send(new { @event = "stopped", code = "failed", message = "Stop Sharing" }); });
                    if (mode == "overload") Send(new { @event = "slow", fps = 24, wanted = (int)Engine.Number(r, "fps") });
                    if (mode == "crash") { Make(r, 2, mode); Environment.Exit(3); }
                    break;
                case "stop":
                    if (started.ValueKind != JsonValueKind.Object) { No("notRecording", ""); break; }
                    Send(Make(started, Math.Max(1.5, clock.Elapsed.TotalSeconds), mode, id)); started = default; break;
                case "cancel": started = default; Send(new { id, ok = true }); break;
                case "hello": Send(new { id, ok = true, version = 1 }); break;
                case "refresh": Send(new { id, ok = true }); break;
                default: No("unknown", cmd); break;
            }
        }
        return 0;
    }

    static (int w, int h) Size(JsonElement r)
    {
        if (Engine.Text(r, "source") == "audio") return (0, 0);
        if (Engine.Text(r, "source") == "area") { var a = Engine.List(r, "rect").Select(v => v.GetDouble()).ToArray(); return ((int)a[2] / 2 * 2, (int)a[3] / 2 * 2); }
        return (1280, 720);
    }

    /// <summary>The files a recording would leave: a test picture, a low voice-like tone and a higher one; the sound tracks start before and after the video.</summary>
    static object Make(JsonElement r, double secs, string mode, int id = 0)
    {
        var dir = Engine.Text(r, "dir"); var (w, h) = Size(r); int fps = (int)Engine.Number(r, "fps");
        var audio = new List<object>(); string video = "";
        if (w > 0) { video = Path.Combine(dir, "video.mov"); Ff.RunAsync($"-y -f lavfi -i testsrc2=s={w}x{h}:r={fps} -t {Ff.F(secs)} -c:v libx264 -preset ultrafast -crf 20 -pix_fmt yuv420p -g {fps} -bf 0 {Ff.Q(video)}").Wait(); }
        void Tone(string kind, double hz, double delay, double len)
        {
            var f = Path.Combine(dir, kind + ".caf"); Ff.RunAsync($"-y -f lavfi -i sine=f={hz}:r=48000 -t {Ff.F(len)} -c:a pcm_s16le {Ff.Q(f)}").Wait();
            audio.Add(new { kind, file = f, delay, seconds = len });
        }
        if (Engine.Flag(r, "mic") && mode != "nomic") Tone("mic", 220, w > 0 ? -0.2 : 0, secs + 0.2);
        if (Engine.Flag(r, "sys") && mode != "noscreen") Tone("sys", 660, w > 0 ? 0.5 : 0.1, secs - 0.5);
        int slots = (int)Math.Round(secs * fps), skipped = mode == "overload" ? slots * 3 / 5 : 0;
        return new { id, ok = true, duration = w > 0 ? secs : 0, video, width = w, height = h, fps, audio, report = new { encoder = "generated", hardware = false, slots, written = slots - skipped, skipped } };
    }
}
#endif
