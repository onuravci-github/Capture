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
///   --shots=folder        opens and uses every screen, checks it and saves pictures (language: --lang=en|tr; --part=main|editor: only half of it)
///   --checkhelper=folder  checks the files written by  capture-helper --selftest folder  (on a Mac)
/// CREAPS_DATA_DIR must be set to an empty folder.
/// </summary>
static class MacTests
{
    public static readonly List<MacDisplay> FakeDisplays = [new(1, 0, true, new Rect(0, 0, 1512, 982), 2), new(2, 1, false, new Rect(1512, -98, 1920, 1080), 1)];
    static int fail, ok;
    static void Check(string name, bool good, object info = null) { if (good) ok++; else fail++; Console.WriteLine((good ? "PASS  " : "FAIL  ") + name + (info == null ? "" : "  [" + info + "]")); }

    public static bool TryRun(string[] args, out int code)
    {
        code = 0;
        string V(string k) => args.FirstOrDefault(a => a.StartsWith(k))?[k.Length..];
        string engine = V("--enginetest="), shots = V("--shots="), helper = V("--checkhelper=");
        if (engine == null && shots == null && helper == null) return false;
        if (AppPaths.Override == null) { Console.WriteLine("CREAPS_DATA_DIR must be set"); code = 2; return true; }
        Loc.Init(V("--lang=") ?? "en");
        MacNative.TestDisplays = FakeDisplays; MacNative.TestMouse = new Point(700, 500); ShotToast.NoAutoHide = true;
        Engine.TestHelper = (Environment.ProcessPath, "--fakehelper");
        if (Loc.Lang == "tr") Files.TestCutline = "/Applications/Cutline.app";   // one language with, one without the Cutline button
        try { if (helper != null) CheckHelper(helper); else if (engine != null) EngineTests(engine).GetAwaiter().GetResult(); else Shots(shots, V("--part=")); } catch (Exception x) { Check("no exception", false, x); }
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

    /// <summary>What the real helper wrote in its own test on a Mac: length, frame rate, key frames, both displays, silence in the gap.</summary>
    static void CheckHelper(string dir)
    {
        foreach (var (sub, w) in new[] { ("one", 640), ("two", 960) })
        {
            var v = Path.Combine(dir, sub, "video.mov"); var a = Path.Combine(dir, sub, "sys.caf");
            Check(sub + ": size", Ff.ProbeSize(v) == (w, 480), Ff.ProbeSize(v));
            double d = Ff.ProbeDuration(v); Check(sub + ": length", d is > 2.7 and < 3.3, d);
            Check(sub + ": H.264, 60 frames/s", Probe(v, "-show_entries stream=codec_name,avg_frame_rate") == "h264,60/1", Probe(v, "-show_entries stream=codec_name,avg_frame_rate"));
            var frames = Probe(v, "-show_entries packet=pts_time,flags").Split('\n').Select(l => l.Trim().Split(',')).Where(p => p.Length > 1).ToList();
            var times = frames.Select(p => double.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture)).ToList();
            Check(sub + ": constant frame rate", times.Zip(times.Skip(1), (x, y) => Math.Abs(y - x - 1 / 60.0)).All(e => e < 0.002), times.Count);
            Check(sub + ": a key frame every second", frames.Count(p => p[1].StartsWith("K")) >= 3, frames.Count(p => p[1].StartsWith("K")));
            Check(sub + ": sound", Loud(a, 0, 0.5, "anull") > -30, Loud(a, 0, 0.5, "anull")); Check(sub + ": the gap is silence", Loud(a, 1.0, 0.3, "anull") < -60, Loud(a, 1.0, 0.3, "anull"));
            // a white bar moves in every picture: repeated ones mean that the writer dropped some
            var kept = Ff.RunWithTimeout(Ff.Ffmpeg, $"-hide_banner -i {Ff.Q(v)} -vf mpdecimate=hi=64:lo=32:frac=0.0001 -f null -", 20000).stderr; var m = Regex.Matches(kept, @"frame=\s*(\d+)"); int distinct = m.Count == 0 ? 0 : int.Parse(m[^1].Groups[1].Value);
            Check(sub + ": pictures in motion are not lost", distinct >= times.Count * 0.85, $"{distinct} of {times.Count}");
            var png = Path.Combine(dir, sub + ".png"); Ff.RunAsync($"-y -ss 1 -i {Ff.Q(v)} -frames:v 1 -update 1 {Ff.Q(png)}").Wait(); Check(sub + ": picture", File.Exists(png));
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
        AppBuilder.Configure<App>().UseSkia().UseHarfBuzz().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        var app = App.Me; var outDir = Path.Combine(AppPaths.Data, "out");
        app.TestStart(new Settings { OutputDir = outDir, Language = Loc.Lang, DetectedEncoder = "x264" });
        void Shot(string name, Window of)
        {
            Pump(0.35);
            using var b = of.CaptureRenderedFrame(); Check("picture " + name, b != null);
            b?.Save(Path.Combine(dir, name + ".png"), new PngBitmapEncoderOptions());
        }
        if (part != "editor") Recording(app, Shot);
        if (part != "main") Editors(app, Shot, dir);
    }

    static void Recording(App app, Action<string, Window> Shot)
    {
        var S = app.S; Task shoot, start;
        var asked = new List<string>(); Dialog.TestAnswer = (t, _) => { asked.Add(t); return true; };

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

        // ---- a recording from start to end
        start = app.StartRecording(null, null); Check("countdown appears", Pump(8, () => app.Countdown != null)); Pump(1.25); Shot("08-countdown", app.Countdown);
        Check("recording runs", Pump(15, () => start.IsCompleted) && app.Session != null, app.LastMessage); Check("main window is out of the way", app.Main == null);
        Check("menu while recording", app.TestMenuText.StartsWith(Loc.T("mac.tray.stop")) && !app.TestMenuText.Contains(Loc.T("tray.start"))); SameMenu("recording");
        Pump(1.2); Shot("09-indicator", app.Pill); Shot("10-area-frame", app.Frame); Check("indicator shows both sounds", app.Session?.HasMic == true && app.Session.HasSys);
        var stop = app.StopRecording(); Pump(15, () => stop.IsCompleted); var rv = app.LastReview; Check("review opens, indicator is gone", rv != null && app.Pill == null && app.Frame == null); Check("menu after recording", app.TestMenuText == idle); SameMenu("after recording");
        Pump(6, () => rv.View.FramesShown > 0); Pump(1.5); Check("first picture", rv.View.FramesShown > 0); Shot("11-review", rv);
        int before = rv.View.FramesShown; rv.TestToggle(); Pump(8, () => rv.View.FramesShown > before); Pump(1); double at = rv.View.Position; int shown = rv.View.FramesShown - before; Check("plays", rv.View.Playing && at is > 0.5 and < 1.6 && shown >= 12, $"{at:0.00} s, {shown} pictures"); Shot("12-review-playing", rv);
        Check("stops at the end", Pump(5, () => !rv.View.Playing) && Math.Abs(rv.Range.pos - rv.Range.end) < 0.1, rv.Range);
        rv.TestTrim(0.4, 1.3); Pump(1); Shot("13-review-trimmed", rv);
        rv.MouseDown(new Point(450, 420), MouseButton.Left); rv.MouseUp(new Point(450, 420), MouseButton.Left); Pump(0.5);
        var export = rv.TestExport("mp4", "high"); Pump(20, () => export.IsCompleted); double len = export.Result == null ? 0 : Ff.ProbeDuration(export.Result); Check("trimmed export", Math.Abs(len - 0.9) < 0.15, $"{len:0.00} {rv.StatusText}"); Shot("14-review-saved", rv);
        var toast = ShotToast.Recording(export.Result, 0.9, true); Pump(8, () => toast.IsCompleted); Pump(1); Shot("15-notification-video", toast.Result); ShotToast.CloseAll();
        rv.Close(); Pump(0.4); Check("closing after saving asks nothing", !rv.IsVisible && asked.Count == 0, string.Join(",", asked));

        // ---- audio only, stopped by macOS
        S.CountdownOn = false; Fake("stopped"); start = app.StartRecording(SourceKind.Audio, null); Pump(10, () => start.IsCompleted);
        Check("ended by macOS: review opens by itself", Pump(15, () => app.LastReview is { } r && r != rv)); rv = app.LastReview; Pump(2); Shot("16-review-audio", rv);
        Check("ended by macOS: says so", ShotToast.Open.Count == 1); if (ShotToast.Open.Count > 0) Shot("17-notification-ended", ShotToast.Open[0]); ShotToast.CloseAll();
        rv.Close(); Check("closing without saving asks first", Pump(3, () => !rv.IsVisible) && asked.LastOrDefault() == Loc.T("review.unsavedTitle"), asked.LastOrDefault());

        // ---- permissions refused
        asked.Clear(); Fake("noscreen"); S.Source = "screen"; app.ShowMain(); w = app.Main; Check("missing permission is explained", Pump(8, () => w.ScreenNoteShown)); Shot("18-no-screen-permission", w);
        start = app.StartRecording(null, null); Pump(10, () => start.IsCompleted); Check("first time: only macOS asks", app.Session == null && asked.Count == 0 && S.ScreenAsked && app.Main == w, string.Join(",", asked));
        start = app.StartRecording(null, null); Pump(10, () => start.IsCompleted); Check("refused: no recording, a way to System Settings", app.Session == null && asked.Contains(Loc.T("mac.access.screenTitle")) && !app.Busy, string.Join(",", asked)); Shot("19-refused", w);
        shoot = app.TakeScreenshot(); Pump(10, () => shoot.IsCompleted); Check("refused: no screenshot either", app.Shot == null && asked.Count == 2, asked.Count);
        // the version before had the permission, an unsigned update loses it
        S.HadScreenAccess = true; S.LastVersion = "0.0.1"; _ = Permissions.Check(); Check("lost after an update: says so", Pump(8, () => w.LostNoteShown && !w.ScreenNoteShown)); Shot("18b-lost-permission", w);
        asked.Clear(); start = app.StartRecording(null, null); Pump(10, () => start.IsCompleted); Check("lost after an update: no second question", app.Session == null && asked.Count == 0 && Permissions.Lost);
        Fake(""); _ = Permissions.Check(); Check("allowed again: remembered for this version", Pump(8, () => Permissions.Screen && !w.LostNoteShown && !w.ScreenNoteShown) && !Permissions.Lost && S.HadScreenAccess && S.LastVersion == MacUpdate.Version);
        Fake("nomic"); _ = Permissions.Check(); Check("microphone note", Pump(8, () => w.MicNoteShown && !w.ScreenNoteShown)); Shot("20-no-microphone", w);
        Fake("askmic"); _ = Permissions.Check(); Pump(5, () => Permissions.Mic == Access.Ask); start = app.StartRecording(null, null); Pump(12, () => start.IsCompleted); Check("microphone question comes with the first recording", app.Session?.HasMic == true); var abort = app.AbortRecording(); Pump(5, () => abort.IsCompleted); Check("cancelled", app.Session == null && app.Pill == null);
        Fake(""); _ = Permissions.Check(); Pump(3, () => Permissions.Mic == Access.Granted);

        // ---- a question and the update card
        Dialog.TestAnswer = null; var q = Dialog.Make(Loc.T("mac.access.screenTitle"), Loc.T("mac.access.screenText"), Loc.T("mac.access.open"), Loc.T("common.cancel"), out _); q.Show(); Shot("30-question", q); q.Close();
        var u = ShotToast.Update("0.0.9", Loc.Lang == "tr" ? "- Kayıt daha hızlı başlıyor.\n- Yeni kısayollar." : "- Recording starts faster.\n- New shortcuts.", () => { }, () => { }); Shot("31-notification-update", u); ShotToast.CloseAll();
        Tooltips(app, Shot);
        // language switch
        app.ShowMain(); var l0 = app.Main.TabText; app.ChangeLanguage(Loc.Lang == "tr" ? "en" : "tr"); Pump(0.5); Check("language changes at once", app.Main != null && app.Main.TabText != l0, l0 + " → " + app.Main?.TabText); Check("menu changes its language", app.TestMenuText.EndsWith(Loc.T("tray.quit")) && app.TestMenuText != idle); SameMenu("other language"); app.Main?.Close();
        app.ChangeLanguage(Loc.Lang == "tr" ? "en" : "tr");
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
        // Esc leaves everything as it was
        var again = app.TakeScreenshot(); Pump(10, () => again.IsCompleted); var e = app.Shot.Windows[0]; Press(e, Key.Escape, PhysicalKey.Escape); Check("Esc closes all editors", app.Shot == null);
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
