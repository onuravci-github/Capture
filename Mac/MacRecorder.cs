using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Avalonia;

namespace Capture;

/// <summary>What to record or photograph. Region is in macOS' global points.</summary>
public sealed class CaptureTarget
{
    public SourceKind Kind;
    public MacDisplay Display;   // Screen; Region: the display the area is on
    public Rect Region;
    public uint Window;
    public string Title = "";
    public Rect WindowBounds;
}

/// <summary>A window of another app that can be recorded.</summary>
public sealed record MacWindow(uint Id, string App, string Title, Rect Bounds)
{
    public string Name => string.IsNullOrWhiteSpace(Title) || Title == App ? App : $"{App}: {Title}";
    public override string ToString() => Name.Length > 70 ? Name[..69] + "…" : Name;
}

/// <summary>One recording session: the helper records video, microphone and system audio; afterwards ffmpeg mixes the sound to the video.</summary>
public sealed class RecordingSession
{
    readonly Settings s;
    readonly CaptureTarget target;
    readonly Stopwatch clock = new();
    readonly Dictionary<string, double> delays = new();
    bool running;
    public Take Take { get; } = new();
    public TimeSpan Elapsed => clock.Elapsed;
    public bool HasMic { get; private set; }
    public bool HasSys { get; private set; }
    public string Warning { get; private set; } = "";
    public bool VideoEnabled => target.Kind != SourceKind.Audio;

    public RecordingSession(Settings settings, CaptureTarget t)
    {
        s = settings; target = t;
        Take.Started = DateTime.Now;
        Take.Dir = Path.Combine(AppPaths.Cache, "takes", Take.Started.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(Take.Dir);
    }

    static double[] Numbers(Rect r) => [r.X, r.Y, r.Width, r.Height];

    public async Task StartAsync()
    {
        // ffmpeg mixes the sound and saves the result: check first
        if (!Ff.Available) throw new Exception(Loc.T("err.noFfmpeg"));
        if (!VideoEnabled && !s.Mic && !s.SysAudio) throw new Exception(Loc.T("err.noSource"));
        int fps = Math.Clamp(s.Fps, 5, 120);
        var all = MacNative.Displays();
        var px = target.Kind switch
        {
            SourceKind.Screen => new Size(target.Display.PixelW, target.Display.PixelH),
            SourceKind.Region => target.Region.Size * target.Display.Scale,
            SourceKind.Window => target.WindowBounds.Size * MacNative.DisplayAt(target.WindowBounds.Center, all).Scale,
            _ => new Size(all.Sum(d => (double)d.PixelW), all.Max(d => d.PixelH)),
        };
        var args = new Dictionary<string, object>
        {
            ["source"] = target.Kind switch { SourceKind.All => "all", SourceKind.Screen => "display", SourceKind.Region => "area", SourceKind.Window => "window", _ => "audio" },
            ["displays"] = target.Display != null ? new[] { target.Display.Id } : Array.Empty<uint>(),
            ["window"] = target.Window,
            ["fps"] = fps,
            // raw recording: slightly above the "High" target; the fast cut copies this video as it is
            ["kbps"] = (int)(Exporter.TargetMbps((int)px.Width, (int)px.Height, fps, "high") * 1.15 * 1000),
            ["cursor"] = s.DrawMouse, ["mic"] = s.Mic, ["micId"] = s.MicDevice ?? "", ["sys"] = s.SysAudio, ["dir"] = Take.Dir, ["pid"] = Environment.ProcessId,
        };
        if (target.Kind == SourceKind.Region) args["rect"] = Numbers(target.Region.Translate(new Vector(-target.Display.Bounds.X, -target.Display.Bounds.Y)));
        Log.Write($"Recording starts: {target.Kind} {target.Title}");
        JsonElement o;
        try { o = await Engine.Call("start", args, 60000); }
        catch (EngineException e) { Log.Write($"Could not start: {e.Code} {e.Message}"); throw new Exception(Explain(e.Code, e.Message)); }
        running = true;
        clock.Start();
        HasMic = Engine.Flag(o, "mic"); HasSys = Engine.Flag(o, "sys");
        Take.Width = (int)Engine.Number(o, "width"); Take.Height = (int)Engine.Number(o, "height"); Take.Fps = fps;
        if (o.TryGetProperty("delays", out var d) && d.ValueKind == JsonValueKind.Object) foreach (var p in d.EnumerateObject()) delays[p.Name] = p.Value.GetDouble();
        foreach (var w in Engine.List(o, "warnings"))
        {
            string code = Engine.Text(w, "code"), why = code is "noScreenPermission" or "noMicPermission" or "noMic" ? Loc.T("mac.err." + code) : Engine.Text(w, "message");
            Warning += Loc.F(Engine.Text(w, "what") == "mic" ? "warn.micFailed" : "warn.sysFailed", why) + "\n";
            Log.Write($"Recording without {Engine.Text(w, "what")}: {code} {Engine.Text(w, "message")}");
        }
        // our windows opened too late for the first look: leave them out now
        hidden = Engine.Flag(o, "hidden");
        HideWindows();
    }

    bool hidden = true;
    /// <summary>Call after a window of Capture opened during the recording: if there was none at the start, the engine doesn't know Capture yet.</summary>
    public async void HideWindows()
    {
        if (hidden || !running) return;
        try { await Engine.Call("refresh"); } catch (EngineException e) { Log.Write("refresh: " + e.Message); }
    }

    static string Explain(string code, string message) => code switch
    {
        "noScreenPermission" or "noMicPermission" or "noMic" => Loc.T("mac.err." + code),
        "noWindow" => Loc.T("err.windowGone"),
        "noSource" => Loc.T("err.noSource"),
        "noHelper" => Loc.T("mac.err.noHelper"),
        _ => Loc.T("err.videoFailed") + "\n" + message,
    };

    /// <summary>Stops recording and mixes the sound to the video's timeline.</summary>
    public async Task<Take> StopAsync(Action<string> status = null)
    {
        clock.Stop();
        var tracks = new List<(string path, double delay)>();
        double end = 0, dv = 0;
        try
        {
            if (!running) throw new EngineException("helperGone", "");
            var o = await Engine.Call("stop", null, 120000);
            running = false;
            status?.Invoke(Loc.T("status.preparing"));
            var v = Engine.Text(o, "video");
            if (v.Length > 0) { Take.Video = v; dv = Engine.Number(o, "duration"); (Take.Width, Take.Height) = ((int)Engine.Number(o, "width"), (int)Engine.Number(o, "height")); }
            if (o.TryGetProperty("report", out var rep) && rep.ValueKind == JsonValueKind.Object)
            {
                Log.Write("Video report: " + rep.GetRawText());
                double slots = Engine.Number(rep, "slots"), skipped = Engine.Number(rep, "skipped");
                // a hiccup at the start isn't worth a word
                if (slots > 0 && skipped / slots > 0.1 && skipped > Take.Fps / 2) Kept = (int)Math.Max(1, Math.Round(Take.Fps * (slots - skipped) / slots));
            }
            foreach (var a in Engine.List(o, "audio"))
            {
                double delay = Engine.Number(a, "delay"), secs = Engine.Number(a, "seconds");
                tracks.Add((Engine.Text(a, "file"), delay)); end = Math.Max(end, delay + secs);
                Log.Write($"Sound {Engine.Text(a, "kind")}: {secs:0.000} s, starts at {delay:0.000}");
            }
        }
        catch (EngineException e)
        {
            // the engine died or failed: the video is written in pieces of 10 s, so keep what is on the disk
            Log.Write($"Saving what is there: {e.Code} {e.Message}");
            running = false;
            var v = Path.Combine(Take.Dir, "video.mov");
            if (VideoEnabled && File.Exists(v) && (dv = await Task.Run(() => Ff.ProbeDuration(v))) > 0) { Take.Video = v; (Take.Width, Take.Height) = Ff.ProbeSize(v); }
            foreach (var kind in new[] { "mic", "sys" })
            {
                var f = Path.Combine(Take.Dir, kind + ".caf");
                double secs = File.Exists(f) ? await Task.Run(() => Ff.ProbeDuration(f)) : 0, delay = delays.GetValueOrDefault(kind);
                if (secs > 0) { tracks.Add((f, delay)); end = Math.Max(end, delay + secs); }
            }
        }
        if (VideoEnabled && dv <= 0.05) throw new Exception(Loc.T("err.videoEmpty"));
        Take.Duration = dv > 0 ? dv : end;
        Log.Write($"Recorded: video {dv:0.000} s {Take.Width}x{Take.Height}, {tracks.Count} sound track(s)");
        if (tracks.Count > 0 && Take.Duration > 0.05) Take.Audio = await TakeFiles.MixAsync(Take.Dir, tracks, Take.Duration);
        if (tracks.Count > 0 && !Take.HasAudio && Take.Duration > 0.05) Rescue(tracks.Select(t => t.path));
        if (!Take.HasVideo && !Take.HasAudio) throw new Exception(Problem ?? Loc.T("err.noAudioData"));
        foreach (var t in tracks) try { File.Delete(t.path); } catch { }
        return Take;
    }

    /// <summary>Pictures a second (on average) if this Mac was too slow for the chosen rate, otherwise 0.</summary>
    public int Kept { get; private set; }

    /// <summary>Something the user must know although the recording is there.</summary>
    public string Problem { get; private set; }

    /// <summary>The sound could not be mixed (a full disk…): put the original files where the user finds them instead of losing them.</summary>
    void Rescue(IEnumerable<string> files)
    {
        int saved = 0;
        foreach (var f in files)
            try { File.Move(f, Exporter.UniquePath(s.OutputDir, Take.DefaultName + " - " + Path.GetFileNameWithoutExtension(f), ".caf")); saved++; }
            catch (Exception e) { Log.Write("Rescue: " + e.Message); }
        if (saved > 0) Problem = Loc.F("mac.err.mix", s.OutputDir);
    }

    /// <summary>Cancels the recording and deletes its files.</summary>
    public async Task AbortAsync()
    {
        clock.Stop();
        if (running) try { await Engine.Call("cancel", null, 20000); } catch (EngineException e) { Log.Write("cancel: " + e.Message); }
        running = false;
        try { Directory.Delete(Take.Dir, true); } catch { }
    }

    public static async Task<List<MacWindow>> Windows()
    {
        var o = await Engine.Call("windows", new() { ["pid"] = Environment.ProcessId }, 20000);
        return Engine.List(o, "windows").Select(w => new MacWindow((uint)Engine.Number(w, "id"), Engine.Text(w, "app"), Engine.Text(w, "title"),
            new Rect(Engine.Number(w, "x"), Engine.Number(w, "y"), Engine.Number(w, "w"), Engine.Number(w, "h")))).ToList();
    }

    public static async Task<List<(string id, string name)>> Microphones()
    {
        var o = await Engine.Call("mics");
        return Engine.List(o, "mics").Select(m => (Engine.Text(m, "id"), Engine.Text(m, "name"))).ToList();
    }
}
