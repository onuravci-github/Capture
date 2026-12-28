#if LOCAL_TESTS
using System.IO;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Capture;

/// <summary>
/// Self-tests of the Mac version (built only with -p:SelfTest=true, never into a release). They run on Windows (preview) and on a
/// real Mac, always with the stand-in engine (FakeHelper.cs): no real screen, microphone, clipboard or shortcut is touched.
///   --enginetest=folder   protocol client, recording, sound alignment, every export format, texts, shortcuts
///   --shots=folder        opens and uses every screen, checks it and saves pictures (language: --lang=en|tr; --part=main|close|editor: only that)
///   --windowtest=folder   (on a Mac, with real windows) the window buttons stand in the middle of the title bar, clicks in the bar arrive
///   --motiontest=folder   (on a rented Mac) the real engine records a moving window, MotionTest.cs
///   --checkmotion=folder  checks such a recording again
///   --checkhelper=folder  checks the files written by  capture-helper --selftest folder  (on a Mac)
/// CREAPS_DATA_DIR must be set to an empty folder.
/// </summary>
static partial class MacTests
{
    public static readonly List<MacDisplay> FakeDisplays = [new(1, 0, true, new Rect(0, 0, 1512, 982), 2), new(2, 1, false, new Rect(1512, -98, 1920, 1080), 1)];
    static int fail, ok;
    static void Check(string name, bool good, object info = null) { if (good) ok++; else fail++; Console.WriteLine((good ? "PASS  " : "FAIL  ") + name + (info == null ? "" : "  [" + info + "]")); }

    public static bool TryRun(string[] args, out int code)
    {
        code = 0;
        string V(string k) => args.FirstOrDefault(a => a.StartsWith(k))?[k.Length..];
        string engine = V("--enginetest="), shots = V("--shots="), helper = V("--checkhelper="), windows = V("--windowtest="), motion = V("--motiontest="), motionFile = V("--checkmotion=");
        if (engine == null && shots == null && helper == null && windows == null && motion == null && motionFile == null) return false;
        if (AppPaths.Override == null) { Console.WriteLine("CREAPS_DATA_DIR must be set"); code = 2; return true; }
        Loc.Init(V("--lang=") ?? "en");
        MacNative.TestDisplays = FakeDisplays; MacNative.TestMouse = new Point(700, 500); ShotToast.NoAutoHide = true;
        Engine.TestHelper = (Environment.ProcessPath, "--fakehelper");
        if (Loc.Lang == "tr") Files.TestCutline = "/Applications/Cutline.app";   // one language with, one without the Cutline button
        try { if (helper != null) CheckHelper(helper); else if (engine != null) EngineTests(engine).GetAwaiter().GetResult(); else if (windows != null) RealWindows(windows); else if (motion != null) Motion(motion, V("--helper=")); else if (motionFile != null) Check("usable, every second moves", CheckMotion(motionFile, "file")); else Shots(shots, V("--part=")); } catch (Exception x) { Check("no exception", false, x); }
        Engine.Restart();
        Check("no text is missing", Loc.MissingKeys.Count == 0, string.Join(", ", Loc.MissingKeys));
        Console.WriteLine($"{ok} passed, {fail} failed");
        code = fail == 0 ? 0 : 1;
        return true;
    }

    static void Fake(string mode) { Environment.SetEnvironmentVariable("CAPTURE_FAKE", mode); Engine.Restart(); }

    // ---------- helpers ----------

    /// <summary>Mean loudness (dB) of a part of a file, after a filter.</summary>
    static double Loud(string file, double from, double len, string filter)
    {
        var r = Ff.RunWithTimeout(Ff.Ffmpeg, $"-hide_banner -nostats -ss {Ff.F(from)} -t {Ff.F(len)} -i {Ff.Q(file)} -vn -af \"{filter},volumedetect\" -f null -", 20000);
        var m = Regex.Match(r.stderr, @"mean_volume: (-?[\d.]+|-inf) dB");
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : -99;
    }
    static string Probe(string file, string what) => Ff.RunWithTimeout(Ff.Ffprobe, $"-v error -select_streams v:0 {what} -of csv=p=0 {Ff.Q(file)}", 20000).stdout.Trim();

    static async Task<string> Refused(Func<Task> act) { try { await act(); return null; } catch (Exception e) { return e.Message; } }

    // ---------- without a window ----------

    static async Task EngineTests(string box)
    {
        Directory.CreateDirectory(box);
        // texts
        foreach (var l in new[] { "en", "tr" })
        {
            Loc.Init(l); string bad = null;
            foreach (var k in Loc.Keys(l)) try { _ = string.Format(Loc.Culture, Loc.T(k), 1, 2, 3, 4, 5); } catch (FormatException) { bad = k; }
            Check($"{l}: format strings", bad == null, bad);
            // words that belong to Windows must not appear on a Mac; these texts are never shown here
            string[] unused = ["ffmpeg.", "creaps.", "update.startFailed", "main.recordHdr", "review.frameNote", "main.encCpu", "tray.readyKey", "tray.ffmpeg", "review.cutline", "main.hkFailed", "region.hintShot"];
            var wrong = Loc.Keys(l).Where(k => !unused.Any(k.StartsWith)).Where(k => Regex.IsMatch(Loc.T(k), @"Windows|\btray\b|tepsi|Ctrl|\bAlt\+|\bWin\b|Backspace\b.*Ctrl|graphics card|ekran kartı", RegexOptions.IgnoreCase)).ToList();
            Check($"{l}: no Windows words", wrong.Count == 0, string.Join(", ", wrong));
        }
        var (en, tr) = Loc.Diff(); Check("both languages have the same texts", en.Count == 0 && tr.Count == 0, string.Join(",", en.Concat(tr)));
        Loc.Init("en");

        // shortcuts
        var s = new Settings();
        Check("shortcuts look like on a Mac", Hotkey.Show(s.HotkeyToggle) == "⌃⌥X" && Hotkey.Show(s.HotkeyShot) == "⌃⌥C", Hotkey.Show(s.HotkeyToggle) + " " + Hotkey.Show(s.HotkeyShot));
        var defaults = new[] { s.HotkeyToggle, s.HotkeyAudio, s.HotkeyShow, s.HotkeyShot };
        Check("default shortcuts are valid and different", defaults.All(k => Hotkey.TryParse(k, out _, out _)) && defaults.Distinct().Count() == 4);
        Check("shortcut from keys", Hotkey.From(KeyModifiers.Control | KeyModifiers.Alt, Key.X, PhysicalKey.X) == "Ctrl+Alt+X" && Hotkey.TryParse("Ctrl+Alt+X", out uint c1, out uint m1) && (c1 == 7 || OperatingSystem.IsMacOS()) && m1 == 0x1800);
        var azerty = Hotkey.From(KeyModifiers.Meta | KeyModifiers.Shift, Key.Q, PhysicalKey.A);
        Check("other keyboard layouts keep their letter", azerty == "Shift+Cmd+Q" && Hotkey.Show(azerty) == "⇧⌘Q", azerty);
        Check("a modifier alone is no shortcut", Hotkey.From(KeyModifiers.Control, Key.LeftCtrl, PhysicalKey.ControlLeft) == null && !Hotkey.TryParse("Ctrl+Alt", out _, out _));

        // file names
        var odd = Path.Combine(box, OperatingSystem.IsWindows() ? "garip ad çğış" : "garip \"ad\" \\ çğış \\"); Directory.CreateDirectory(odd);
        var tone = Path.Combine(odd, "ses.wav");
        var (code, err) = await Ff.RunAsync($"-y -f lavfi -i sine=f=440 -t 1 {Ff.Q(tone)}"); Check("odd folder names reach ffmpeg", code == 0 && File.Exists(tone), err);
        var name = Path.GetFileName(Exporter.UniquePath(box, ".a:b/c\"d", ".mp4")); Check("file names are cleaned", name == "a_b_c_d.mp4", name);

        // protocol client
        Fake("");
        var wins = await RecordingSession.Windows(); Check("window list", wins.Count == 2 && wins[0].App == "Safari" && wins[0].Name.Contains("Örnek sayfa: Ğ ü ş \"tırnak\"") && wins[1].Name == "Notes", wins.Count);
        Check("microphones", (await RecordingSession.Microphones()).Count == 2);
        Check("unknown command is refused", await Refused(() => Engine.Call("nonsense")) != null);
        await Permissions.Check(); Check("permissions granted", Permissions.Screen && Permissions.Mic == Access.Granted);
        Fake("nomic"); await Permissions.Check(); Check("microphone refused", Permissions.Screen && Permissions.Mic == Access.Denied);
        Fake(""); await Permissions.Check(); Check("a permission that was turned on is noticed", Permissions.Mic == Access.Granted);

        // recording: sizes, sound alignment
        Settings.NoSave = true;
        s = new Settings { OutputDir = Path.Combine(box, "out"), Fps = 30 };
        var sess = new RecordingSession(s, new CaptureTarget { Kind = SourceKind.Region, Display = FakeDisplays[1], Region = new Rect(1612, 2, 640, 360), Title = "area" });
        await sess.StartAsync(); await Task.Delay(1800); var take = await sess.StopAsync();
        Check("area recording", take.HasVideo && take.HasAudio && take.Width == 640 && take.Height == 360 && take.Duration > 1.5, $"{take.Width}x{take.Height} {take.Duration:0.00}");
        Check("sound is as long as the video", Math.Abs(Ff.ProbeDuration(take.Audio) - take.Duration) < 0.03, Ff.ProbeDuration(take.Audio));
        double early = Loud(take.Audio, 0, 0.4, "highpass=f=550:p=2,highpass=f=550:p=2"), late = Loud(take.Audio, 0.7, 0.6, "highpass=f=550:p=2,highpass=f=550:p=2"), voice = Loud(take.Audio, 0, 0.4, "lowpass=f=300");
        Check("sound that started late stays late", early < late - 15 && late > -35, $"{early} → {late}"); Check("microphone is there from the first moment", voice > -40, voice);

        // every format; the media engine doesn't exist here, so "vt" must fall back to the processor
        await Task.WhenAll(Exporter.Formats.Select(async f =>
        {
            var o = new ExportOptions { Format = f.Id, Quality = f.Id == "mkv" ? "copy" : "medium", Start = 0.5, End = 1.4, FramePos = 1, Encoder = "vt" };
            var path = Path.Combine(box, "fmt" + f.Ext); string why = await Refused(() => Exporter.ExportAsync(take, o, path));
            double d = why == null && f.Id != "png" ? Ff.ProbeDuration(path) : 0;
            bool good = why == null && new FileInfo(path).Length > 500 && (f.Id == "png" || Math.Abs(d - (f.Id == "mkv" ? 1.4 : 0.9)) < 0.25);
            lock (box) Check("export " + f.Id, good, why ?? $"{d:0.00} s");
        }));

        await InStep(box);

        // audio only, a window that is gone, no permission, no source
        sess = new RecordingSession(s, new CaptureTarget { Kind = SourceKind.Audio }); await sess.StartAsync(); await Task.Delay(300); take = await sess.StopAsync();
        Check("audio only", !take.HasVideo && take.HasAudio && take.Duration > 1.4, take.Duration);
        sess = new RecordingSession(s, new CaptureTarget { Kind = SourceKind.Window, Window = 999 }); Check("window that is gone", await Refused(sess.StartAsync) == Loc.T("err.windowGone"));
        sess = new RecordingSession(new Settings { Mic = false, SysAudio = false }, new CaptureTarget { Kind = SourceKind.Audio }); Check("nothing to record", await Refused(sess.StartAsync) == Loc.T("err.noSource"));
        Fake("noscreen");
        sess = new RecordingSession(s, new CaptureTarget { Kind = SourceKind.Screen, Display = FakeDisplays[0] }); Check("screen refused: clear message", await Refused(sess.StartAsync) == Loc.T("mac.err.noScreenPermission"));
        sess = new RecordingSession(s, new CaptureTarget { Kind = SourceKind.Audio }); await sess.StartAsync(); Check("screen refused: the microphone still records, with a warning", sess.HasMic && !sess.HasSys && sess.Warning.Contains(Loc.T("mac.err.noScreenPermission"))); await sess.AbortAsync();
        Check("cancelled recording leaves no files", !Directory.Exists(sess.Take.Dir));
        Fake("nomic");
        sess = new RecordingSession(s, new CaptureTarget { Kind = SourceKind.Screen, Display = FakeDisplays[0] }); await sess.StartAsync(); Check("microphone refused: video and Mac sound go on, with a warning", !sess.HasMic && sess.HasSys && sess.Warning.Contains(Loc.T("mac.err.noMicPermission"))); await sess.AbortAsync();
        Fake("overload"); int told = 0; void OnSlow(int f, int w) => told = f; Engine.Slow += OnSlow;
        sess = new RecordingSession(s, new CaptureTarget { Kind = SourceKind.Screen, Display = FakeDisplays[0] }); await sess.StartAsync(); await Task.Delay(300); await sess.StopAsync(); Engine.Slow -= OnSlow;
        Check("a Mac that can't keep up: the app hears it", told == 24 && sess.Kept is > 0 and < 30, $"{told}, on average {sess.Kept}");
        Fake("crash");
        var died = new TaskCompletionSource(); void OnDied() => died.TrySetResult(); Engine.Died += OnDied;
        sess = new RecordingSession(s, new CaptureTarget { Kind = SourceKind.Screen, Display = FakeDisplays[0] }); await sess.StartAsync(); await Task.WhenAny(died.Task, Task.Delay(15000)); Engine.Died -= OnDied;
        take = await sess.StopAsync(); Check("engine crash: the recording is saved from the files", died.Task.IsCompleted && take.HasVideo && take.HasAudio && Math.Abs(take.Duration - 2) < 0.1, take.Duration);
        Fake(""); Check("the engine starts again after a crash", (await RecordingSession.Windows()).Count == 2);
        sess = new RecordingSession(s, new CaptureTarget { Kind = SourceKind.Audio }); await sess.StartAsync(); Directory.CreateDirectory(Path.Combine(sess.Take.Dir, "audio.wav"));   // ffmpeg can't write there
        var lost = await Refused(() => sess.StopAsync()); Check("mixing fails: the original sound is kept", lost == Loc.F("mac.err.mix", s.OutputDir) && Directory.GetFiles(s.OutputDir, "*.caf").Length == 2, lost);
        Ff.TestMissing = true; sess = new RecordingSession(s, new CaptureTarget { Kind = SourceKind.Audio }); Check("ffmpeg missing: clear message", await Refused(sess.StartAsync) == Loc.T("err.noFfmpeg")); Ff.TestMissing = false;

        Check("release notes by language", MacUpdate.Notes("New\r\n\r\n## Türkçe\r\nYeni", true) == "Yeni" && MacUpdate.Notes("New\n\n## Türkçe\nYeni", false) == "New");
    }

    /// <summary>
    /// What the real helper wrote in its own test on a Mac (report.json says how it went). It is checked against what the engine promises on
    /// every Mac: right length, every picture at its own time, sound in step, missing pictures evenly spread and all accounted for. How many it
    /// manages depends on the Mac; the "easy" recording is one this Mac can carry, and there nothing may be missing.
    /// </summary>
    static void CheckHelper(string dir)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "report.json")));
        var all = doc.RootElement.EnumerateArray().ToList();
        // what only a busy machine can spoil: one of the tries has to be right. Everything else must be right in every one
        var speed = new List<(string test, string what, bool good)>();
        foreach (var r in all)
        {
            double N(string k) => Engine.Number(r, k);
            var src = Engine.List(r, "sources").ToList(); double P(string k) => Engine.Number(src[0], k);
            string test = Engine.Text(r, "test"), name = Engine.Text(r, "folder"); int fps = (int)N("fps"), rate = (int)N("rate"), round = (int)N("round"), stride = (int)N("stride"), slots = (int)N("slots"), written = (int)N("written");
            Console.WriteLine($"INFO  {name}: {fps} fps, encoder {Engine.Text(r, "encoder")} ({(Engine.Flag(r, "hardware") ? "hardware" : "software")}), one picture handed over in {N("writeMs")} ms (worst {N("writeMsWorst")}), painted or copied in {N("paintMs")} ms (worst {N("paintMsWorst")}), encoder full for up to {N("busyMsWorst")} ms ({N("busyTicks")} times), writer stood still {N("stallMs")} ms, test stood still {N("feedGapMs")} ms");
            Console.WriteLine($"INFO  {name}: offered {P("offered")}, shown {P("shown")}, pushed out {P("pushedOut")}, passed over {P("passedOver")}, left {P("left")}; places {slots}, written {written} ({N("repeated")} repeated), skipped {N("skipped")}, longest gap {N("longestGap")}; first {P("firstTime"):0.000}, last {P("lastTime"):0.000}, start {N("origin"):0.000}");
            Console.WriteLine($"INFO  {name}: up to {N("waitingMost")} pictures waited for the encoder, {N("waitedMsWorst")} ms at most; {N("finishMs")} ms to write the rest after the end");

            var v = Path.Combine(dir, name, "video.mov"); var audio = Engine.List(r, "audio").FirstOrDefault();
            Check(name + ": size", Ff.ProbeSize(v) == ((int)N("width"), (int)N("height")), Ff.ProbeSize(v));
            Check(name + ": H.264", Probe(v, "-show_entries stream=codec_name") == "h264");
            double len = Ff.ProbeDuration(v), wall = N("wall");
            Check(name + ": as long as it really took", Math.Abs(len - wall) < 1.5 / fps + 0.002 && Math.Abs(len - N("duration")) < 0.002, $"{len:0.000} of {wall:0.000} s");
            Check(name + ": every offered picture is accounted for", src.All(x => Engine.Number(x, "offered") == Engine.Number(x, "shown") + Engine.Number(x, "pushedOut") + Engine.Number(x, "passedOver") + Engine.Number(x, "left") && Engine.Number(x, "left") >= 0));

            var packets = Probe(v, "-show_entries packet=pts_time,flags").Split('\n').Select(l => l.Trim().Split(',')).Where(p => p.Length > 1).ToList();
            var places = packets.Select(p => double.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture) * fps).ToList();
            var at = places.Select(p => (int)Math.Round(p)).ToList();
            Check(name + ": all on the grid of the frame rate", places.All(p => Math.Abs(p - Math.Round(p)) < 0.05) && at.Zip(at.Skip(1), (x, y) => y > x).All(x => x) && at[0] == 0 && at[^1] == slots - 1, $"{at[0]}…{at[^1]} of {slots}");
            Check(name + ": as many pictures as reported", at.Count == written && slots == written + N("skipped"), $"{at.Count} / {written}");
            var keys = places.Where((_, k) => packets[k][1].StartsWith('K')).Append(slots).ToList();
            double apart = keys.Zip(keys.Skip(1), (x, y) => (y - x) / fps).Max();

            // where the white bar stands tells when a picture was made: compare with the place it got in the video
            var rows = Raw($"-i {Ff.Q(v)} -vf \"crop={round * stride}:2:0:240,format=gray\" -fps_mode passthrough -f rawvideo -"); int width = round * stride;
            Check(name + ": every picture can be read", rows.Length == at.Count * width * 2, rows.Length / (width * 2));
            var perSecond = new int[slots / fps + 1]; double ahead = 0, behind = 0; int distinct = 0, before = -1; double offset = N("origin") - N("begin");
            for (int k = 0; k < Math.Min(at.Count, rows.Length / (width * 2)); k++)
            {
                var row = rows.AsSpan(k * width * 2, width); int left = -1, right = -1;
                for (int x = 0; x < width; x++) if (row[x] > 190) { if (left < 0) left = x; right = x; }
                if (left < 0) continue;
                int shown = (int)Math.Round((left == 0 && right < 38 ? right - 39 : left) / (double)stride);
                double due = (offset + (at[k] + 0.5) / fps) * rate; int expected = (int)due;
                int off = ((shown - expected) % round + round + round / 2) % round - round / 2;   // pictures ahead (+) or behind (-)
                ahead = Math.Max(ahead, off * 1000.0 / rate); behind = Math.Max(behind, -off * 1000.0 / rate);
                if (shown != before) { distinct++; perSecond[at[k] / fps]++; } before = shown;
            }
            Check(name + ": no picture comes too early", ahead <= 52, $"{ahead:0} ms");
            Check(name + ": no picture comes too late", behind <= 52 + N("feedGapMs"), $"{behind:0} ms");
            // a gap may only be longer than the even step when the whole Mac stood still (our timer didn't run); a full encoder is no excuse
            double gap = at.Zip(at.Skip(1), (x, y) => y - x).DefaultIfEmpty(slots).Max() * 1000.0 / fps;
            bool even = gap <= 400 + N("stallMs");
            // counting losses isn't enough, the recording must be usable: different pictures in every full second, the first one too (what comes
            // after the last one is only a few places long). With a hardware encoder, as in nearly every Mac: nearly all. Without one what the
            // slowest Mac we test on can do (SelfTest.enough)
            bool hard = Engine.Flag(r, "hardware"); int need = hard || test == "easy" ? rate * 9 / 10 : Math.Max(10, (int)N("need"));
            var full = perSecond.Take(slots / fps).ToList(); bool usable = full.Count > 0 && full.Min() >= need, lost = test == "easy" && !(at.Count == slots && P("pushedOut") + P("passedOver") == 0 && distinct >= P("shown") - 1);
            speed.Add((test, $"{name}: {string.Join(", ", full)} different pictures in the seconds ({need} needed, {(hard ? "hardware" : "software")} encoder), longest gap {gap:0} ms (400 + {N("stallMs")} standstill allowed), key frames up to {apart:0.00} s apart{(test == "easy" ? $", {P("pushedOut") + P("passedOver")} lost" : "")}", usable && even && apart < 1.3 && !lost));

            // colours: what a player shows, which goes by the marks in the file, is what was on the screen
            var marks = Probe(v, "-show_entries stream=color_range,color_space,color_transfer,color_primaries").Split(',');
            Check(name + ": marked as BT.709, video range", marks.SequenceEqual(["tv", "bt709", "bt709", "bt709"]), string.Join(", ", marks));
            var line = Raw($"-ss 1 -i {Ff.Q(v)} -vf \"crop=iw:2:0:240,format=rgb24\" -frames:v 1 -f rawvideo -"); int across = (int)N("width");
            string Colour(int from, int to) => Enumerable.Range(from, to - from).GroupBy(x => (line[x * 3], line[x * 3 + 1], line[x * 3 + 2])).MaxBy(g => g.Count()).Key.ToString();
            bool Near(string found, int red, int green, int blue) { var c = found.Trim('(', ')').Split(',').Select(int.Parse).ToArray(); return Math.Abs(c[0] - red) <= 6 && Math.Abs(c[1] - green) <= 6 && Math.Abs(c[2] - blue) <= 6; }
            bool line2 = line.Length >= across * 3; string first = line2 ? Colour(0, width) : ""; Check(name + ": the right red", line2 && Near(first, 230, 51, 64), first);
            if (test == "two")
            {
                string second = line2 ? Colour(width, across) : ""; Check(name + ": the right blue from the other display", line2 && Near(second, 51, 102, 230), second);
                // the small display stands at 640,120 and is 320x240: black above and below it, straight edges
                var frame = Raw($"-ss 1 -i {Ff.Q(v)} -vf format=gray -frames:v 1 -f rawvideo -"); bool Black(int x, int y) => frame[y * across + x] < 12;
                Check(name + ": each display in its place", frame.Length == across * 480 && Black(700, 60) && Black(700, 112) && !Black(700, 126) && !Black(646, 240) && !Black(954, 240) && !Black(700, 354) && Black(700, 368) && !Black(300, 10));
            }

            // sound: a tone from 0.5 s after the start, silent from 1.3 to 2 s
            var caf = Path.Combine(dir, name, "sys.caf"); double delay = Engine.Number(audio, "delay");
            Check(name + ": sound", Loud(caf, 0, 0.5, "anull") > -30, Loud(caf, 0, 0.5, "anull")); Check(name + ": the gap is silence", Loud(caf, 1.0, 0.3, "anull") < -60, Loud(caf, 1.0, 0.3, "anull"));
            var mixed = TakeFiles.MixAsync(Path.Combine(dir, name), [(caf, delay)], N("duration")).Result; double heard = Onset(mixed), should = 0.5 - offset;
            Check(name + ": the sound starts with its picture", Math.Abs(heard - should) < 0.02, $"heard at {heard:0.000} s, made at {should:0.000} s, delay {delay:0.000}");
            var png = Path.Combine(dir, name + ".png"); Ff.RunAsync($"-y -ss 1 -i {Ff.Q(v)} -frames:v 1 -update 1 {Ff.Q(png)}").Wait(); Check(name + ": picture", File.Exists(png));
        }
        foreach (var g in speed.GroupBy(x => x.test))
        {
            foreach (var x in g) Console.WriteLine($"INFO  speed {(x.good ? "enough" : "NOT enough")}, {x.what}");
            Check(g.Key + (g.Key == "easy" ? ": no picture is lost" : ": usable, pictures spread evenly, key frames every second"), g.Any(x => x.good), $"{g.Count(x => x.good)} of {g.Count()} tries");
        }
        Check("all recordings are there", new[] { "one", "two", "full", "easy" }.All(k => all.Any(r => Engine.Text(r, "test") == k)));
    }

    /// <summary>What ffmpeg writes to its output.</summary>
    static byte[] Raw(string args)
    {
        using var p = Ff.StartProcess(Ff.Ffmpeg, "-hide_banner -nostdin -v error " + args); var err = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream(); p.StandardOutput.BaseStream.CopyTo(ms); p.WaitForExit(); return ms.ToArray();
    }

    /// <summary>When the first sound of a file is heard (s).</summary>
    static double Onset(string file)
    {
        var b = Raw($"-i {Ff.Q(file)} -vn -ac 1 -ar 48000 -f s16le -");
        for (int i = 0; i + 1 < b.Length; i += 2) if (Math.Abs((int)BitConverter.ToInt16(b, i)) > 1500) return i / 2 / 48000.0;
        return -1;
    }

    /// <summary>When the picture turns white (s).</summary>
    static double Flash(string file)
    {
        var times = Probe(file, "-show_entries packet=pts_time").Split('\n').Select(t => double.Parse(t.Trim().TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture)).Order().ToList();
        var b = Raw($"-i {Ff.Q(file)} -vf scale=1:1,format=gray -fps_mode passthrough -f rawvideo -"); int i = Array.FindIndex(b, x => x > 128);
        return i < 0 || i >= times.Count ? -1 : times[i];
    }

    /// <summary>A flash and a click at the same moment, recorded with sound that starts earlier (as measured on a real Mac) or later than the video: together in every saved file?</summary>
    static async Task InStep(string box)
    {
        var dir = Path.Combine(box, "step"); Directory.CreateDirectory(dir); var video = Path.Combine(dir, "video.mov");
        await Ff.RunAsync($"-y -f lavfi -i color=black:s=320x240:r=60 -t 4 -vf \"drawbox=c=white:t=fill:enable='gte(t,1.9999)'\" -c:v libx264 -preset ultrafast -g 60 -bf 0 -pix_fmt yuv420p {Ff.Q(video)}");
        foreach (double delay in new[] { -0.4720997949, 0.35 })
        {
            string c = delay.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), caf = Path.Combine(dir, "sys.wav");
            // silence, then a tone that starts exactly at the flash: written by hand, a filter would switch a whole block at once
            int rate = 48000, first = (int)Math.Round((2 - delay) * rate), count = 5 * rate; double raw = first / (double)rate;
            using (var w = new BinaryWriter(File.Create(caf)))
            {
                w.Write("RIFF"u8); w.Write(36 + count * 2); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(count * 2);
                for (int k = 0; k < count; k++) w.Write((short)(k < first ? 0 : 16000 * Math.Cos((k - first) * 2 * Math.PI * 1000 / rate)));
            }
            var take = new Take { Dir = dir, Video = video, Duration = 4, Width = 320, Height = 240, Fps = 60, Started = DateTime.Now }; take.Audio = await TakeFiles.MixAsync(dir, [(caf, delay)], 4);
            double should = raw + delay; Check($"start difference {c} s is corrected in the mixed sound", Math.Abs(Onset(take.Audio) - should) < 0.002, $"click {Onset(take.Audio):0.0000}, right would be {should:0.0000}, uncorrected {raw:0.0000}");
            foreach (var (fmt, q, start) in new[] { ("mp4", "high", 0.0), ("mp4", "copy", 1.3), ("mov", "copy", 0.0), ("mkv", "copy", 1.3), ("webm", "medium", 0.7) })
            {
                var o = new ExportOptions { Format = fmt, Quality = q, Start = start, End = 3.5, Encoder = "x264" }; var path = Path.Combine(dir, $"saved-{c}-{q}.{fmt}");
                await Exporter.ExportAsync(take, o, path); double f = Flash(path), s = Onset(path);
                Check($"saved {fmt} ({q}, from {start}): sound and picture together, start difference {c}", Math.Abs((s - f) - (should - 2)) < 0.012, $"flash {f:0.000}, click {s:0.000}");
            }
        }
    }

    // ---------- with windows ----------

    /// <summary>Runs the app's real message loop (timers included) for a while, or until the condition holds.</summary>
    static bool Pump(double seconds, Func<bool> until = null)
    {
        var frame = new DispatcherFrame(); var end = DateTime.Now.AddSeconds(seconds); bool met = false;
        var t = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Normal, (_, _) => { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); if (until?.Invoke() == true) met = true; if (met || DateTime.Now > end) frame.Continue = false; });
        t.Start(); Dispatcher.UIThread.PushFrame(frame); t.Stop();
        return met;
    }

    static void Shots(string dir, string part)
    {
        Directory.CreateDirectory(dir);
        AppBuilder.Configure<App>().UseSkia().UseHarfBuzz().WithAppFont().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        var app = App.Me; var outDir = Path.Combine(AppPaths.Data, "out");
        app.TestStart(new Settings { OutputDir = outDir, Language = Loc.Lang, DetectedEncoder = "x264" });
        void Shot(string name, Window of)
        {
            Pump(0.35);
            using var b = of.CaptureRenderedFrame(); Check("picture " + name, b != null);
            b?.Save(Path.Combine(dir, name + ".png"), new PngBitmapEncoderOptions());
        }
        if (part is null or "main") Recording(app, Shot);
        if (part is null or "close") NeverLost(app);
        if (part is null or "editor") Editors(app, Shot, dir);
    }

    static void Recording(App app, Action<string, Window> Shot)
    {
        var S = app.S; Task shoot, start;
        var asked = new List<string>(); Dialog.TestAnswer = (t, _) => { asked.Add(t); return true; };
        Dialog.TestChoice = t => { asked.Add(t); return Answer.Other; };

        // ---- menu bar: always the same menu and items, a second menu object would end the app on a Mac
        var menuItems = app.TestMenu.Items.ToList(); var appMenu = NativeMenu.GetMenu(app); string idle = app.TestMenuText;
        void SameMenu(string when) => Check("menu stays the same object: " + when, app.TestMenu.Items.SequenceEqual(menuItems) && NativeMenu.GetMenu(app) == appMenu && menuItems.OfType<NativeMenuItem>().All(i => !string.IsNullOrEmpty(i.Header)), app.TestMenuText);
        Check("menu when idle", idle.StartsWith(Loc.T("tray.start") + "   ⌃⌥X") && !idle.Contains(Loc.T("mac.tray.stop")) && idle.EndsWith(Loc.T("tray.quit")), idle);

        // ---- main window
        app.ShowMain(); var w = app.Main;
        Pump(8, () => w.MicList.ItemCount == 3); Check("microphones listed", w.MicList.ItemCount == 3, w.MicList.ItemCount); Shot("01-main", w);
        void Click(Control c, Window of) { var p = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), of).Value; of.MouseMove(p); of.MouseDown(p, MouseButton.Left); of.MouseUp(p, MouseButton.Left); Pump(0.15); }
        Click(w.Cards["window"], w); Pump(5, () => w.WindowList.ItemCount == 2); Check("windows listed", w.WindowList.ItemCount == 2 && S.Source == "window"); Shot("02-window", w);
        Click(w.Cards["audio"], w); Check("source is remembered", S.Source == "audio"); Shot("03-audio", w);
        w.OpenSettings(); Shot("04-settings", w);
        Check("last choices are not remembered by default", !S.RememberChoices && w.Remember.IsChecked == false);
        w.Remember.IsChecked = true; S.ShotMode = "free"; Check("remember: switched on", S.RememberChoices && S.Source == "audio");
        w.Remember.IsChecked = false; Check("switched off: everything is standard again at once, the card too", !S.RememberChoices && S.Source == "screen" && S.ShotMode == "area" && w.Cards["screen"].IsChecked == true);
        S.HotkeyToggle = ""; app.HotkeyErrors.Add("⌃⌥K"); w.Close(); Pump(0.2); S.HotkeyToggle = "Ctrl+Alt+X";

        // ---- area: draw it with the mouse, then the main window shows it
        S.Source = "screen"; app.ShowMain(); w = app.Main; RegionSelector.Current = null;
        var picked = app.PickRegion(); Pump(5, () => RegionSelector.Current?.All(r => r.IsVisible) == true);
        var sel = RegionSelector.Current[0]; Shot("05-area-empty", sel); _ = app.StartRecording(null, null); _ = app.TakeScreenshot(); Pump(0.3);
        sel.MouseMove(new Point(300, 200)); sel.MouseDown(new Point(300, 200), MouseButton.Left); sel.MouseMove(new Point(700, 420)); sel.MouseMove(new Point(1100, 650)); sel.MouseUp(new Point(1100, 650), MouseButton.Left); Shot("06-area", sel);
        sel.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); Pump(3, () => picked.IsCompleted);
        Check("shortcuts wait while an area is picked", !app.Busy && app.Session == null);
        Check("area chosen", picked.IsCompletedSuccessfully && picked.Result && (S.RegionX, S.RegionY, S.RegionW, S.RegionH) == (300, 200, 800, 450), $"{S.RegionX},{S.RegionY} {S.RegionW}x{S.RegionH}");
        Check("all area windows closed", RegionSelector.Current.All(r => !r.IsVisible)); Click(w.Cards["screen"], w); S.Source = "region";
        w.Close(); Pump(0.2); app.ShowMain(); w = app.Main; Shot("07-main-area", w);

        // ---- the shortcut with an area from before: shown first, waits for the OK
        RegionSelector Waiting() => RegionSelector.Current?.FirstOrDefault(r => r.IsVisible && r.Area.Width > 0);
        void Hot(int id = 1) => app.TestHotkey(id);
        void Key1(Window of, Key k, PhysicalKey p) => of.KeyPress(k, RawInputModifiers.None, p, null);
        RegionSelector.Current = null; Hot(); Check("area from before: waits for the OK", Pump(8, () => Waiting() != null) && !Pump(1, () => app.Countdown != null || app.Session != null)); sel = Waiting();
        Check("it shows the area from before, movable", sel.Area == new Rect(300, 200, 800, 450), sel.Area); Check("hint names the shortcut", sel.HintText.Contains("Return / ⌃⌥X"), sel.HintText); Shot("07b-area-waiting", sel); Shot("07c-area-waiting-other-display", RegionSelector.Current[1]);
        Hot(2); Hot(4); Pump(0.3); Check("the other shortcuts do nothing meanwhile", sel.IsVisible && app.Shot == null && app.Session == null);
        Key1(sel, Key.Escape, PhysicalKey.Escape); Check("Esc: no recording, the choice stays, the main window is back", Pump(4, () => !app.Busy) && app.Session == null && app.Countdown == null && S.Source == "region" && S.RegionW == 800 && app.Main?.IsVisible == true);
        Hot(); Pump(5, () => Waiting() != null); Hot(); Check("the shortcut again confirms", Pump(4, () => app.Countdown != null) && app.Main == null); Hot(); Check("in the countdown it still cancels, the choice stays", Pump(4, () => !app.Busy) && app.Session == null && S.Source == "region" && S.RegionW == 800);
        int keepW = S.RegionW; S.RegionW = 0; RegionSelector.Current = null; Hot(); Pump(4, () => RegionSelector.Current?.All(r => r.IsVisible) == true); Hot(); Check("without an area the shortcut waits until one is drawn", !Pump(0.4, () => app.Countdown != null) && RegionSelector.Current.All(r => r.IsVisible)); Key1(RegionSelector.Current[0], Key.Escape, PhysicalKey.Escape); Pump(3, () => !app.Busy); S.RegionW = keepW;
        // an area on the other display: its buttons are there
        (S.RegionX, S.RegionY, S.RegionW, S.RegionH) = (1512, -98, 1920, 1080); Hot(); Pump(5, () => Waiting() != null); Check("a whole other display", Waiting() == RegionSelector.Current[1]); Shot("07d-area-waiting-whole", Waiting()); Key1(RegionSelector.Current[0], Key.Escape, PhysicalKey.Escape); Pump(3, () => !app.Busy);
        // the start button uses the area that is written above it
        (S.RegionX, S.RegionY, S.RegionW, S.RegionH) = (300, 200, 800, 450); app.ShowMain(); Pump(0.3); Click(app.Main.RecordButton, app.Main); Check("start button: no second question", Pump(5, () => app.Countdown != null)); Hot(); Pump(3, () => !app.Busy);

        // ---- a recording from start to end
        Hot(); Pump(5, () => Waiting() != null); sel = Waiting(); Drag(sel, new Point(700, 425), new Point(750, 445)); Check("the waiting area can be moved", sel.Area == new Rect(350, 220, 800, 450), sel.Area); Drag(sel, new Point(1150, 670), new Point(1160, 680)); Check("and resized", sel.Area == new Rect(350, 220, 810, 460), sel.Area);
        Key1(sel, Key.Enter, PhysicalKey.Enter); start = Task.Run(async () => { while (app.Busy) await Task.Delay(20); }); Check("countdown appears", Pump(8, () => app.Countdown != null)); Pump(1.25); Shot("08-countdown", app.Countdown);
        Check("recording runs", Pump(15, () => start.IsCompleted) && app.Session != null, app.LastMessage); Check("main window is out of the way", app.Main == null);
        Check("the moved area is recorded, the next recording starts from the standard source", app.LastTarget is { Kind: SourceKind.Region } t0 && t0.Region == new Rect(350, 220, 810, 460) && S.Source == "screen" && S.RegionW == 0);
        Check("menu while recording", app.TestMenuText.StartsWith(Loc.T("mac.tray.stop")) && !app.TestMenuText.Contains(Loc.T("tray.start"))); SameMenu("recording");
        Pump(1.2); Shot("09-indicator", app.Pill); Shot("10-area-frame", app.Frame); Check("indicator shows both sounds", app.Session?.HasMic == true && app.Session.HasSys);
        var stop = app.StopRecording(); Pump(15, () => stop.IsCompleted); var rv = app.LastReview; Check("review opens, indicator is gone", rv != null && app.Pill == null && app.Frame == null); Check("menu after recording", app.TestMenuText.Replace(Loc.T("mac.tray.unsaved") + " | ", "") == idle && app.TestMenuText != idle, app.TestMenuText); SameMenu("after recording");
        Pump(6, () => rv.View.FramesShown > 0); Pump(1.5); Check("first picture", rv.View.FramesShown > 0); Shot("11-review", rv);
        int before = rv.View.FramesShown; rv.TestToggle(); Pump(8, () => rv.View.FramesShown > before); Pump(1); double at = rv.View.Position; int shown = rv.View.FramesShown - before; Check("plays", rv.View.Playing && at is > 0.5 and < 1.6 && shown >= 12, $"{at:0.00} s, {shown} pictures"); Shot("12-review-playing", rv);
        Check("stops at the end", Pump(5, () => !rv.View.Playing) && Math.Abs(rv.Range.pos - rv.Range.end) < 0.1, rv.Range);
        rv.TestTrim(0.4, 1.3); Pump(1); Shot("13-review-trimmed", rv);
        rv.MouseDown(new Point(450, 420), MouseButton.Left); rv.MouseUp(new Point(450, 420), MouseButton.Left); Pump(0.5);
        var export = rv.TestExport("mp4", "high"); Pump(20, () => export.IsCompleted); double len = export.Result == null ? 0 : Ff.ProbeDuration(export.Result); Check("trimmed export", Math.Abs(len - 0.9) < 0.15, $"{len:0.00} {rv.StatusText}"); Shot("14-review-saved", rv);
        var toast = ShotToast.Recording(export.Result, 0.9, true); Pump(8, () => toast.IsCompleted); Pump(1); Shot("15-notification-video", toast.Result); ShotToast.CloseAll();
        rv.Close(); Pump(0.4); Check("closing after saving asks nothing", !rv.IsVisible && asked.Count == 0, string.Join(",", asked));

        // ---- audio only, stopped by macOS
        S.CountdownOn = false; S.RememberChoices = true; S.Source = "region"; (S.RegionX, S.RegionY, S.RegionW, S.RegionH) = (300, 200, 800, 450); Hot(); Pump(5, () => Waiting() != null); Hot(); Check("remember on: source and area are kept", Pump(12, () => app.Session != null && !app.Busy) && S.Source == "region" && S.RegionW == 800); var ab = app.AbortRecording(); Pump(5, () => ab.IsCompleted); S.RememberChoices = false; S.ForgetChoices();
        Fake("stopped"); start = app.StartRecording(SourceKind.Audio, null); Pump(10, () => start.IsCompleted);
        Check("ended by macOS: review opens by itself", Pump(15, () => app.LastReview is { } r && r != rv)); rv = app.LastReview; Pump(2); Shot("16-review-audio", rv);
        Check("ended by macOS: says so", ShotToast.Open.Count == 1); if (ShotToast.Open.Count > 0) Shot("17-notification-ended", ShotToast.Open[0]); ShotToast.CloseAll();
        rv.Close(); Check("closing without saving asks first", Pump(3, () => !rv.IsVisible) && asked.LastOrDefault() == Loc.T("review.unsavedTitle"), asked.LastOrDefault());
        Check("\"Don't Save\" deletes the recording", Pump(6, () => !Directory.Exists(rv.TakeFolder)));

        // ---- a Mac that can't keep up
        Fake("overload"); S.Source = "screen"; start = app.StartRecording(null, null); Pump(12, () => start.IsCompleted); Check("too slow: told during the recording", Pump(6, () => ShotToast.Open.Count == 1)); if (ShotToast.Open.Count > 0) Shot("17b-notification-slow", ShotToast.Open[0]);
        stop = app.StopRecording(); Pump(15, () => stop.IsCompleted); Check("too slow: told after the recording", app.LastReview is { SlowNoteShown: true }); Pump(1.5); Shot("17c-review-slow", app.LastReview); app.LastReview.Close(); Pump(0.3); ShotToast.CloseAll();
        Check("no note when everything went well", !rv.SlowNoteShown);

        // ---- permissions refused
        asked.Clear(); Fake("noscreen"); S.Source = "screen"; app.ShowMain(); w = app.Main; Check("missing permission is explained", Pump(8, () => w.ScreenNoteShown)); Shot("18-no-screen-permission", w);
        start = app.StartRecording(null, null); Pump(10, () => start.IsCompleted); Check("first time: only macOS asks", app.Session == null && asked.Count == 0 && S.ScreenAsked && app.Main == w, string.Join(",", asked));
        start = app.StartRecording(null, null); Pump(10, () => start.IsCompleted); Check("refused: no recording, a way to System Settings", app.Session == null && asked.Contains(Loc.T("mac.access.screenTitle")) && !app.Busy, string.Join(",", asked)); Shot("19-refused", w);
        shoot = app.TakeScreenshot(); Pump(10, () => shoot.IsCompleted); Check("refused: no screenshot either", app.Shot == null && asked.Count == 2, asked.Count);
        // the version before had the permission, an unsigned update loses it
        S.HadScreenAccess = true; S.LastVersion = "0.0.1"; _ = Permissions.Check(); Check("lost after an update: says so", Pump(8, () => w.LostNoteShown && !w.ScreenNoteShown)); Shot("18b-lost-permission", w);
        asked.Clear(); start = app.StartRecording(null, null); Pump(10, () => start.IsCompleted); Check("lost after an update: no second question", app.Session == null && asked.Count == 0 && Permissions.Lost); Check("lost after an update: said once", w.StatusText.Length > 0 && !w.StatusShown, w.StatusText);
        Fake(""); _ = Permissions.Check(); Check("allowed again: remembered for this version", Pump(8, () => Permissions.Screen && !w.LostNoteShown && !w.ScreenNoteShown) && !Permissions.Lost && S.HadScreenAccess && S.LastVersion == MacUpdate.Version);
        Fake("nomic"); _ = Permissions.Check(); Check("microphone note", Pump(8, () => w.MicNoteShown && !w.ScreenNoteShown)); Check("no old message about the permission", !w.StatusShown, w.StatusText); Shot("20-no-microphone", w);
        Fake("askmic"); _ = Permissions.Check(); Pump(5, () => Permissions.Mic == Access.Ask); start = app.StartRecording(null, null); Pump(12, () => start.IsCompleted); Check("microphone question comes with the first recording", app.Session?.HasMic == true); var abort = app.AbortRecording(); Pump(5, () => abort.IsCompleted); Check("cancelled", app.Session == null && app.Pill == null);
        Fake(""); _ = Permissions.Check(); Pump(3, () => Permissions.Mic == Access.Granted);

        // ---- a question and the update card
        Dialog.TestAnswer = null; var q = Dialog.Make(Loc.T("mac.access.screenTitle"), Loc.T("mac.access.screenText"), Loc.T("mac.access.open"), Loc.T("common.cancel"), out _); q.Show(); Shot("30-question", q); q.Close();
        q = Dialog.Make(Loc.T("review.unsavedTitle"), Loc.T("review.unsavedText"), Loc.T("common.save"), Loc.T("common.cancel"), out var answer, other: Loc.T("mac.review.dontSave")); q.Show(); Shot("30b-question-save", q);
        q.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); Check("Return saves", !q.IsVisible && answer() == Answer.Yes);
        q = Dialog.Make(Loc.T("pill.cancelTitle"), Loc.T("pill.cancelText"), Loc.T("common.delete"), Loc.T("mac.keepRecording"), out answer, danger: true); q.Show(); Shot("30c-question-delete", q);
        q.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); bool still = q.IsVisible; q.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Check("Return deletes nothing, Esc closes", still && !q.IsVisible && answer() == Answer.No);
        var u = ShotToast.Update("0.0.9", Loc.Lang == "tr" ? "- Kayıt daha hızlı başlıyor.\n- Yeni kısayollar." : "- Recording starts faster.\n- New shortcuts.", () => { }, () => { }); Shot("31-notification-update", u); ShotToast.CloseAll();
        Tooltips(app, Shot);
        // language switch
        app.ShowMain(); var l0 = app.Main.TabText; app.ChangeLanguage(Loc.Lang == "tr" ? "en" : "tr"); Pump(0.5); Check("language changes at once", app.Main != null && app.Main.TabText != l0, l0 + " → " + app.Main?.TabText); Check("menu changes its language", app.TestMenuText.EndsWith(Loc.T("tray.quit")) && app.TestMenuText != idle); SameMenu("other language"); app.Main?.Close();
        app.ChangeLanguage(Loc.Lang == "tr" ? "en" : "tr");
    }

    /// <summary>Closing the window, whatever happens on the way, only gives a recording up after "Don't Save".</summary>
    static void NeverLost(App app)
    {
        var asked = new List<string>(); Dialog.TestAnswer = (t, _) => { asked.Add(t); return true; };
        var choice = Answer.No; Dialog.TestChoice = t => { asked.Add(t); return choice; };
        var S = app.S; S.CountdownOn = false; string good = S.OutputDir; Fake(""); S.Source = "screen";
        var start = app.StartRecording(null, null); Pump(12, () => start.IsCompleted); Pump(1); var stop = app.StopRecording(); Pump(15, () => stop.IsCompleted); var rv = app.LastReview;
        bool Kept() => rv.IsVisible && !rv.Saved && File.Exists(Path.Combine(rv.TakeFolder, Path.GetFileName(Directory.GetFiles(rv.TakeFolder, "video.*").First())));
        int Files() => Directory.Exists(good) ? Directory.GetFiles(good).Length : 0;
        Check("menu leads to the unsaved recording", app.TestMenuText.Contains(Loc.T("mac.tray.unsaved")), app.TestMenuText);

        asked.Clear(); choice = Answer.No; rv.Close(); Pump(0.5); Check("Cancel: the window stays", Kept() && asked.SequenceEqual([Loc.T("review.unsavedTitle")]), string.Join(",", asked));

        // the folder can't be written
        var file = Path.Combine(AppPaths.Data, "a-file"); File.WriteAllText(file, ""); S.OutputDir = Path.Combine(file, "x");
        asked.Clear(); choice = Answer.Yes; rv.Close(); Pump(6, () => asked.Count == 2 && !rv.Exporting); Pump(0.3);
        Check("saving fails: says so, the window stays", Kept() && asked.SequenceEqual([Loc.T("review.unsavedTitle"), Loc.T("review.saveFailed")]), string.Join(",", asked)); S.OutputDir = good;

        // closed while saving, "Stop saving", then Cancel
        int before = Files(); asked.Clear(); choice = Answer.No; var export = rv.TestExport("mp4", "high"); bool ran = rv.Exporting; rv.Close(); Pump(10, () => export.IsCompleted); Pump(0.5);
        Check("saving stopped: asks again, the window stays, no half file", ran && Kept() && export.Result == null && Files() == before && asked.SequenceEqual([Loc.T("review.busyTitle"), Loc.T("review.unsavedTitle")]), $"{string.Join(",", asked)} {Files() - before} files");

        // one frame as PNG is not the recording
        export = rv.TestExport("png", "high"); Pump(10, () => export.IsCompleted); Pump(0.3); Check("a saved frame doesn't count as the recording", export.Result != null && Kept());

        asked.Clear(); choice = Answer.Yes; rv.Close(); bool closed = Pump(20, () => !rv.IsVisible); var saved = Directory.GetFiles(good, "*.mp4").OrderByDescending(File.GetLastWriteTimeUtc).First();
        Check("Save: saved as a video, then closed", closed && Files() == before + 2 && Ff.ProbeDuration(saved) > 0.5 && asked.SequenceEqual([Loc.T("review.unsavedTitle")]), $"{Path.GetFileName(saved)} {Ff.ProbeDuration(saved):0.00} s");
        Pump(8, () => ShotToast.Open.Count > 0); ShotToast.CloseAll(); Check("menu: nothing unsaved any more", !app.TestMenuText.Contains(Loc.T("mac.tray.unsaved")));
        Dialog.TestAnswer = null; Dialog.TestChoice = null;
    }

    // ---------- real windows ----------

    /// <summary>
    /// On a Mac: opens the main and the review window for real (generated recording) and measures the window buttons, then clicks in the
    /// title bar the way macOS delivers it. Elsewhere the same steps run without real windows, to keep the test itself working.
    /// </summary>
    static void RealWindows(string dir)
    {
        Directory.CreateDirectory(dir); bool mac = OperatingSystem.IsMacOS();
        if (mac) { MacNative.TestDisplays = null; MacNative.TestMouse = null; }
        var builder = mac ? Program.Build() : AppBuilder.Configure<App>().UseSkia().UseHarfBuzz().WithAppFont().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
        builder.Start((a, _) =>
        {
            var end = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            Dispatcher.UIThread.Post(async () => { try { await Bars(dir, mac); Check("window test ran to its end", true); } catch (Exception e) { Check("no exception", false, e); } finally { end.Cancel(); } });
            a.Run(end.Token);
        }, []);
        Check("window test had enough time", ok > 0 && fail + ok > 10, ok + fail);
    }

    static async Task Bars(string dir, bool mac)
    {
        var app = App.Me; app.TestStart(new Settings { OutputDir = Path.Combine(AppPaths.Data, "out"), Language = Loc.Lang, DetectedEncoder = "x264", Source = "screen", CountdownOn = false });
        static async Task<bool> Until(double seconds, Func<bool> f) { var end = DateTime.Now.AddSeconds(seconds); while (!f()) { if (DateTime.Now > end) return false; await Task.Delay(50); } return true; }
        static Point Middle(Control c, Window of) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), of).Value;
        static IntPtr Handle(Window w) => w.TryGetPlatformHandle().Handle;
        void Place(string when, Window w)
        {
            if (!mac) { Check("window buttons (only on a Mac): " + when, w.ExtendClientAreaTitleBarHeightHint == TitleBar.Height); return; }
            var (x, y, _) = MacNative.WindowButtonPlace(Handle(w), 0, 0);
            Check("window buttons in the middle of the bar: " + when, Math.Abs(y - TitleBar.Height / 2) <= 1.5 && x is > 22 and < 32, $"middle of the close button {x:0.0}, {y:0.0}");
        }
        async Task Press(string what, Control c, Window w, Func<bool> worked)
        {
            var p = Middle(c, w); Check(what + " is in the title bar", p.Y is > 0 and < TitleBar.Height, p);
            if (mac)
            {
                var (_, _, hit) = MacNative.WindowButtonPlace(Handle(w), p.X, p.Y); Check(what + ": nothing of macOS lies over it", hit.Contains("Avn"), hit);
                MacNative.Click(Handle(w), p.X, p.Y);
            }
            else { w.MouseMove(p); w.MouseDown(p, MouseButton.Left); w.MouseUp(p, MouseButton.Left); }
            Check(what + ": a click works", await Until(3, worked), p);
        }
        // only this window, not the screen
        async Task Picture(string name, Window w) { await Task.Delay(400); if (mac) try { using var p = System.Diagnostics.Process.Start("/usr/sbin/screencapture", ["-x", "-l" + MacNative.Number(Handle(w)), Path.Combine(dir, name + ".png")]); await p.WaitForExitAsync(); } catch (Exception e) { Console.WriteLine("no picture: " + e.Message); } }

        app.ShowMain(); var m = app.Main; await Task.Delay(1500); Place("main window", m); await Picture("main", m);
        await Press("tab", m.TabSettings, m, () => m.SettingsShown); await Task.Delay(500); Place("after another height", m); await Picture("settings", m);
        bool top = m.Topmost; await Press("pin", m.Pin, m, () => m.Topmost != top); await Press("pin again", m.Pin, m, () => m.Topmost == top);
        await Press("first tab", m.TabRecord, m, () => !m.SettingsShown);

        var start = app.StartRecording(null, null); Check("generated recording", await Until(15, () => start.IsCompleted) && app.Session != null, app.LastMessage); await Task.Delay(800); _ = app.StopRecording();
        Check("review window", await Until(20, () => app.LastReview is { IsVisible: true })); var rv = app.LastReview; await Task.Delay(1500); Place("review window", rv); await Picture("review", rv);
        rv.Width += 60; rv.Height += 30; await Task.Delay(600); Place("after another size", rv);
        app.ShowMain(); await Task.Delay(800); Place("window behind", rv); Place("main window again", app.Main);
        if (mac)
        {
            rv.Activate(); rv.WindowState = WindowState.FullScreen; bool full = await Until(6, () => rv.WindowState == WindowState.FullScreen); await Task.Delay(2500); await Picture("review-full-screen", rv);
            rv.WindowState = WindowState.Normal; await Task.Delay(4000); Console.WriteLine("full screen reached: " + full); Place("after full screen", rv); await Picture("review-after-full-screen", rv);
        }
        Dialog.TestChoice = _ => Answer.Other; app.Main?.Close(); rv.Close(); Check("review closes", await Until(5, () => !rv.IsVisible));
    }

    static void Editors(App app, Action<string, Window> Shot, string dir)
    {
        Fake(""); var shoot = app.TakeScreenshot(); Pump(10, () => shoot.IsCompleted); Check("an editor on every display", app.Shot?.Windows.Count == 2, app.LastMessage);
        var a1 = app.Shot.Windows[0]; Check("picture in full resolution", a1.PictureSize == (3024, 1964), a1.PictureSize); Shot("21-shot-empty", a1);
        Editor(app, a1, Shot, dir);
    }

    static void Drag(Window w, Point from, Point to, RawInputModifiers mods = RawInputModifiers.None)
    {
        w.MouseMove(from, mods); w.MouseDown(from, MouseButton.Left, mods);
        for (int i = 1; i <= 6; i++) w.MouseMove(from + (to - from) * (i / 6.0), mods);
        w.MouseUp(to, MouseButton.Left, mods); Pump(0.05);
    }

    static Color Pixel(Bitmap b, int x, int y)
    {
        using var one = new RenderTargetBitmap(new PixelSize(1, 1)); using (var dc = one.CreateDrawingContext()) dc.DrawImage(b, new Rect(x, y, 1, 1), new Rect(0, 0, 1, 1));
        var px = new byte[4]; var pin = System.Runtime.InteropServices.GCHandle.Alloc(px, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { one.CopyPixels(new PixelRect(0, 0, 1, 1), pin.AddrOfPinnedObject(), 4, 4); } finally { pin.Free(); }
        return one.Format == Avalonia.Platform.PixelFormat.Rgba8888 ? Color.FromArgb(px[3], px[0], px[1], px[2]) : Color.FromArgb(px[3], px[2], px[1], px[0]);
    }

    static void Editor(App app, AnnotateWindow a, Action<string, Window> shot, string dir)
    {
        static void Press(Window w, Key k, PhysicalKey p, bool cmd = false, bool shift = false) { var m = (cmd ? OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control : 0) | (shift ? RawInputModifiers.Shift : 0); w.KeyPress(k, m, p, null); Pump(0.05); }
        Moves(app, a, shot); Press(a, Key.A, PhysicalKey.A); Press(a, Key.C, PhysicalKey.C);
        // rectangle selection in points (0,0 = top left of the display): 200,130 – 1400,770
        Drag(a, new(200, 130), new(1400, 770)); Check("area selected, drawing starts", a.Selected && a.Tool == "arrow", a.Tool);
        Press(a, Key.R, PhysicalKey.R); Drag(a, new(300, 210), new(740, 415));
        Press(a, Key.E, PhysicalKey.E); Press(a, Key.D5, PhysicalKey.Digit5); Drag(a, new(860, 230), new(1280, 440));
        Press(a, Key.A, PhysicalKey.A); Press(a, Key.D3, PhysicalKey.Digit3); Drag(a, new(1040, 675), new(775, 480));
        Press(a, Key.P, PhysicalKey.P); Press(a, Key.D4, PhysicalKey.Digit4); Drag(a, new(330, 700), new(560, 730));
        Press(a, Key.M, PhysicalKey.M); Drag(a, new(270, 310), new(700, 310));
        Press(a, Key.B, PhysicalKey.B); Drag(a, new(400, 520), new(620, 640));
        Press(a, Key.N, PhysicalKey.N); Press(a, Key.D1, PhysicalKey.Digit1); foreach (var p in new[] { new Point(300, 210), new Point(860, 230) }) { a.MouseMove(p); a.MouseDown(p, MouseButton.Left); a.MouseUp(p, MouseButton.Left); Pump(0.05); }
        Press(a, Key.T, PhysicalKey.T); Press(a, Key.F, PhysicalKey.F); a.MouseMove(new(800, 712)); a.MouseDown(new(800, 712), MouseButton.Left); a.MouseUp(new(800, 712), MouseButton.Left); Pump(0.2);
        Check("text box opens", a.Editing != null); a.KeyTextInput(Loc.T("annot.demoText")); Pump(0.2); shot("22-shot-typing", a); Press(a, Key.Enter, PhysicalKey.Enter);
        Press(a, Key.F, PhysicalKey.F); Check("nine drawings", a.Drawings == 9, a.Drawings); shot("23-shot-drawn", a);
        Press(a, Key.Z, PhysicalKey.Z, cmd: true); Check("undo", a.Drawings == 8); Press(a, Key.Z, PhysicalKey.Z, cmd: true, shift: true); Check("redo", a.Drawings == 9);
        Press(a, Key.V, PhysicalKey.V); Drag(a, new(907, 577), new(957, 607)); shot("24-shot-moved", a); Press(a, Key.Back, PhysicalKey.Backspace); Check("delete a drawing", a.Drawings == 8, a.Drawings); Press(a, Key.Z, PhysicalKey.Z, cmd: true); Press(a, Key.Z, PhysicalKey.Z, cmd: true);
        using (var b = a.RenderSelection()) { Check("result has the exact pixels of the area", b.PixelSize == new PixelSize(2400, 1280), b.PixelSize); var inside = Pixel(b, 2350, 1200); Check("result is the clear picture, not the dimmed one", inside.A == 255 && inside.R > 0x30, inside); }

        // rotation: transparent corners in PNG, white in JPEG
        a.SetRotation(12); Pump(0.1); shot("25-shot-rotated", a);
        string png = Path.Combine(dir, "result-rotated.png"), jpg = Path.Combine(dir, "result-rotated.jpg"); a.SaveImage(png); a.SaveImage(jpg);
        using (var p = new Bitmap(png)) using (var j = new Bitmap(jpg)) { var c = Pixel(p, 2, 2); var d = Pixel(j, 2, 2); Check("outside is transparent in PNG, white in JPEG", c.A == 0 && d is { R: > 240, G: > 240, B: > 240 }, $"{c} {d}"); }

        // freeform on the second display: the first one lets go
        var two = app.Shot.Windows[1]; two.SetShotMode("free", true); Pump(0.1);
        var centre = new Point(960, 540); Point On(double g, double r = 1) => new(centre.X + 420 * r * Math.Cos(g), centre.Y + 300 * r * Math.Sin(g));
        two.MouseMove(On(0)); two.MouseDown(On(0), MouseButton.Left); for (int i = 1; i <= 66; i++) { two.MouseMove(On(i * Math.PI / 32, 1 + 0.08 * Math.Sin(i))); if (i == 40) { Pump(0.05); shot("26-shot-freeform-drawing", two); } } two.MouseUp(On(66 * Math.PI / 32), MouseButton.Left); Pump(0.1);
        Check("freeform selected, only one selection", two.FreeSelection && two.Selected && !a.Selected); shot("27-shot-freeform", two);
        two.SaveImage(png = Path.Combine(dir, "result-freeform.png")); using (var p = new Bitmap(png)) { var c = Pixel(p, 2, 2); var m = Pixel(p, p.PixelSize.Width / 2, p.PixelSize.Height / 2); Check("freeform: transparent outside, solid inside", c.A == 0 && m.A == 255, $"{c} {m} {p.PixelSize}"); }

        // all displays in one picture
        a.SetShotMode("full", true); Pump(0.05); a.MouseMove(new(700, 300)); app.Shot.SelectAll(a); Pump(0.3);
        var all = app.Shot.Windows[0]; Check("all displays in one picture", app.Shot.Windows.Count == 1 && all.PictureSize == (6864, 2160) && all.Selected, all.PictureSize); shot("28-shot-all-displays", all);
        using (var b = all.RenderSelection()) Check("all displays: full resolution", b.PixelSize == new PixelSize(6864, 2160), b.PixelSize);
        var save = all.SaveAndClose(); Pump(20, () => save.IsCompleted); Check("saved and closed", save.Result != null && File.Exists(save.Result) && app.Shot == null, save.Result);
        Pump(1); Check("notification after saving", ShotToast.Open.Count == 1); if (ShotToast.Open.Count > 0) shot("29-notification-shot", ShotToast.Open[0]); ShotToast.CloseAll();
        // the last choices: not written down, or (setting) used again
        AnnotateWindow Again() { var t = app.TakeScreenshot(); Pump(10, () => t.IsCompleted); return app.Shot.Windows[0]; }
        var S = app.S; Check("off: nothing was written down", (S.ShotMode, S.AnnotTool, S.AnnotSize, S.AnnotColor) == ("area", "rect", 4, 0)); var w1 = Again(); w1.SelectWhole(); Press(w1, Key.P, PhysicalKey.P); Press(w1, Key.OemPlus, PhysicalKey.Equal); app.Shot.Close(); w1 = Again();
        Check("off: the next screenshot starts with the rectangle, the thickness stays", w1.Mode == "area" && w1.Choices == ("rect", 5, AnnotateWindow.Palette[0]) && S.AnnotSize == 5 && S.AnnotTool == "rect", $"{w1.Mode} {w1.Choices}");
        S.RememberChoices = true; w1.SetShotMode("free", true); w1.SelectWhole(); Press(w1, Key.E, PhysicalKey.E); Press(w1, Key.D5, PhysicalKey.Digit5); Press(w1, Key.OemPlus, PhysicalKey.Equal); app.Shot.Close(); w1 = Again();
        Check("on: the next one starts like the last", w1.Mode == "free" && w1.Choices == ("ellipse", 6, AnnotateWindow.Palette[4]) && app.Shot.Windows[1].Mode == "free", $"{w1.Mode} {w1.Choices}"); S.RememberChoices = false; S.ForgetChoices(); app.Shot.Close(); Pump(0.2);
        // Esc leaves everything as it was
        var again = app.TakeScreenshot(); Pump(10, () => again.IsCompleted); var e = app.Shot.Windows[0]; Press(e, Key.Escape, PhysicalKey.Escape); Check("Esc closes all editors", app.Shot == null);
    }

    /// <summary>Every kind of drawing is dragged to another place with the mouse, on a Retina display (2 pixels per point); drawing still goes first.</summary>
    static void Moves(App app, AnnotateWindow a, Action<string, Window> shot)
    {
        var cmd = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        void Tool(Key k, PhysicalKey p) { a.KeyPress(k, RawInputModifiers.None, p, null); Pump(0.02); }
        void Undo() { a.KeyPress(Key.Z, cmd, PhysicalKey.Z, null); Pump(0.02); }
        void Redo() { a.KeyPress(Key.Z, cmd | RawInputModifiers.Shift, PhysicalKey.Z, null); Pump(0.02); }
        void Click(Point p) { a.MouseMove(p); a.MouseDown(p, MouseButton.Left); a.MouseUp(p, MouseButton.Left); Pump(0.05); }
        Drag(a, new(100, 120), new(1400, 800));
        foreach (var (kind, key, phys, from, to, grip) in new (string, Key, PhysicalKey, Point, Point, Point)[]
        {
            ("rect", Key.R, PhysicalKey.R, new(150, 180), new(350, 300), new(250, 181)), ("ellipse", Key.E, PhysicalKey.E, new(420, 180), new(620, 300), new(520, 181)), ("line", Key.L, PhysicalKey.L, new(690, 180), new(890, 300), new(790, 240)),
            ("arrow", Key.A, PhysicalKey.A, new(960, 180), new(1160, 300), new(1040, 228)), ("pen", Key.P, PhysicalKey.P, new(150, 400), new(350, 460), new(250, 430)), ("marker", Key.M, PhysicalKey.M, new(420, 400), new(620, 460), new(520, 430)),
            ("pixel", Key.B, PhysicalKey.B, new(690, 400), new(890, 500), new(691, 450)), ("step", Key.N, PhysicalKey.N, new(1000, 420), new(1000, 420), new(1000, 420)), ("text", Key.T, PhysicalKey.T, new(200, 640), new(200, 640), new(215, 642)),
        })
        {
            int n = a.Drawings; Tool(key, phys); if (from == to) Click(from); else Drag(a, from, to);
            if (kind == "text") { a.KeyTextInput("Creaps"); Pump(0.1); a.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); Pump(0.05); }
            var m = a.Marks[^1]; Check(kind + " drawn", a.Drawings == n + 1 && m.Kind == kind, m.Kind);
            Tool(kind == "arrow" ? Key.R : Key.A, kind == "arrow" ? PhysicalKey.R : PhysicalKey.A);
            a.MouseMove(grip); bool shown = a.CursorNow == StandardCursorType.SizeAll; a.MouseMove(new(1330, 700)); bool gone = a.CursorNow == StandardCursorType.Cross;
            var b0 = m.Bounds; Drag(a, grip, grip + new Point(40, 30)); var b1 = m.Bounds; Check(kind + ": move cursor on it, cross beside it", shown && gone);
            Check(kind + ": dragged with another tool", a.Drawings == n + 1 && Math.Abs(b1.X - b0.X - 80) < 0.6 && Math.Abs(b1.Y - b0.Y - 60) < 0.6 && a.Chosen == null, $"{b1.X - b0.X:0.0}, {b1.Y - b0.Y:0.0}");
            Undo(); var b2 = m.Bounds; Redo(); var b3 = m.Bounds; Undo(); Check(kind + ": undo and redo", b2 == b0 && b3 == b1);
        }
        shot("21b-moves", a);
        int c = a.Drawings; var rect = a.Marks[0]; var r0 = rect.Bounds;
        Tool(Key.R, PhysicalKey.R); Drag(a, new(180, 210), new(300, 270)); Check("a new shape starts inside a rectangle", a.Drawings == c + 1 && rect.Bounds == r0); Undo();
        Tool(Key.A, PhysicalKey.A); Drag(a, new(790, 450), new(850, 380)); Check("an arrow starts inside a pixelated part", a.Drawings == c + 1); Undo();
        Tool(Key.P, PhysicalKey.P); Drag(a, new(250, 430), new(280, 380)); Check("the pen writes over its own strokes", a.Drawings == c + 1); Undo();
        Tool(Key.N, PhysicalKey.N); Click(new(250, 181)); Check("a number is put on a line with a click", a.Drawings == c + 1); Undo();
        var pen = a.Marks.First(m => m.Kind == "pen"); var p0 = pen.Bounds; Tool(Key.P, PhysicalKey.P); a.MouseMove(new(250, 430)); bool cross = a.CursorNow == StandardCursorType.Cross; a.KeyPress(OperatingSystem.IsMacOS() ? Key.LWin : Key.LeftCtrl, cmd, OperatingSystem.IsMacOS() ? PhysicalKey.MetaLeft : PhysicalKey.ControlLeft, null); Check("⌘: the cursor changes at once", cross && a.CursorNow == StandardCursorType.SizeAll, a.CursorNow);
        a.KeyRelease(OperatingSystem.IsMacOS() ? Key.LWin : Key.LeftCtrl, RawInputModifiers.None, OperatingSystem.IsMacOS() ? PhysicalKey.MetaLeft : PhysicalKey.ControlLeft, null); Check("and back when it is let go", a.CursorNow == StandardCursorType.Cross);
        Drag(a, new(250, 430), new(260, 440), cmd); Check("⌘: the pen moves a stroke", a.Drawings == c && pen.Bounds != p0); Undo(); Tool(Key.A, PhysicalKey.A); Drag(a, new(1000, 420), new(1060, 380), cmd); Check("⌘: an arrow starts on a number", a.Drawings == c + 1); Undo();
        Click(new(250, 181)); Check("a click on a drawing selects it and doesn't move it", a.Chosen == rect && rect.Bounds == r0);
        a.MouseMove(new(250, 181)); a.MouseDown(new(250, 181), MouseButton.Left); a.MouseMove(new(300, 220)); a.MouseMove(new(320, 240)); shot("21c-moving", a); a.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); a.MouseUp(new(320, 240), MouseButton.Left); Check("Esc in the middle of a move puts it back", rect.Bounds == r0 && app.Shot != null);
        var area = a.Area; Tool(Key.C, PhysicalKey.C); Drag(a, new(250, 181), new(260, 191)); Check("the area tool moves the area, not the drawing", a.Area.X == area.X + 20 && rect.Bounds == r0); Drag(a, new(260, 191), new(250, 181));
        // pixelate hides what is at its new place, as if it had been drawn there
        void Clear() { while (a.Drawings > 0) { Tool(Key.V, PhysicalKey.V); var b = a.Marks[^1].Kind == "pixel" ? a.Marks[^1].Bounds.Center : default; Undo(); } }
        Clear(); static byte[] Bytes(AnnotateWindow w, PixelRect r) { using var all = w.RenderSelection(); var p = new byte[r.Width * r.Height * 4]; var pin = System.Runtime.InteropServices.GCHandle.Alloc(p, System.Runtime.InteropServices.GCHandleType.Pinned); try { all.CopyPixels(r, pin.AddrOfPinnedObject(), p.Length, r.Width * 4); } finally { pin.Free(); } return p; }
        double Diff(byte[] x, byte[] y) { long s = 0; for (int i = 0; i < x.Length; i++) s += Math.Abs(x[i] - y[i]); return s / (double)x.Length; }
        // the edge of the first card of the made-up desktop lies in both places
        var home = new PixelRect(150, 700, 300, 200); var there = new PixelRect(850, 700, 300, 200); byte[] cleanHome = Bytes(a, home), cleanThere = Bytes(a, there);
        Point At(PixelRect r, double x, double y) => new((area.X + r.X + r.Width * x) / 2, (area.Y + r.Y + r.Height * y) / 2);
        Tool(Key.B, PhysicalKey.B); Drag(a, At(home, 0, 0), At(home, 1, 1)); Tool(Key.A, PhysicalKey.A); var edge = At(home, 0, 0.5); Drag(a, edge, edge + new Point(350, 0)); var moved = Bytes(a, there); double left = Diff(Bytes(a, home), cleanHome);
        Clear(); Tool(Key.B, PhysicalKey.B); Drag(a, At(there, 0, 0), At(there, 1, 1)); var fresh = Bytes(a, there); Check("pixelate moved: the old place is clear, the new one hidden as if drawn there", left == 0 && Diff(moved, fresh) < 0.05 && Diff(fresh, cleanThere) > 0.5, $"{left:0.00} {Diff(moved, fresh):0.000} {Diff(fresh, cleanThere):0.0}");
        Clear(); a.ClearSelection(); Pump(0.05); Check("clean start for the next test", a.Drawings == 0 && !a.Selected);
    }

    static void Tooltips(App app, Action<string, Window> shot)
    {
        // every icon the screens use is drawn by the app itself
        app.ShowMain(); var w = app.Main; Pump(0.2);
        var missing = w.GetVisualDescendants().OfType<GlyphIcon>().Where(i => !GlyphIcon.Known(i.Glyph)).Select(i => ((int)i.Glyph[0]).ToString("X4")).ToList();
        Check("every icon exists", missing.Count == 0, string.Join(",", missing)); w.Close();
    }
}
#endif
