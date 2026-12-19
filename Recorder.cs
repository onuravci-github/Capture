using System.Diagnostics;
using System.IO;
using System.Text;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Capture;

public enum SourceKind { All, Screen, Window, Region, Audio }

public class CaptureTarget
{
    public SourceKind Kind;
    public Native.MonitorInfo Monitor;   // For Region: the screen that fully contains the area (null if none)
    public Native.RECT Region;           // physical pixels, virtual screen coordinates
    public IntPtr Hwnd;
    public string Title = "";
}

/// <summary>The raw parts of a recording and its prepared main files.</summary>
public class Take
{
    public string Dir;
    public string Video;    // raw video (mkv)
    public string Audio;    // mixed audio (wav), aligned to the video
    public string Preview;  // preview (mp4 or wav)
    public double Duration;
    public int Width, Height;
    public double Fps = 60;
    public List<double> Keyframes; // for fast cutting (read on first use)
    public DateTime Started;
    public bool HasVideo => Video != null;
    /// <summary>HDR10 recording (HEVC 10-bit, BT.2020 PQ); SdrNits is the display's SDR white for tone-mapped exports.</summary>
    public bool Hdr;
    public double SdrNits = 203;
    public bool HasAudio => Audio != null;
    public string DefaultName => Loc.F("file.recording", Started.ToString("yyyy-MM-dd HH-mm-ss"));
}

/// <summary>Records one endpoint (microphone or system audio) into a WAV file with WASAPI.</summary>
sealed class AudioRec : IDisposable
{
    IWaveIn cap;
    WaveFileWriter writer;
    WasapiOut silence;
    long bytes;
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Path;
    public WaveFormat Format;
    public string Name;
    public float Peak; // peak level of the last buffer (for the meter)
    public double Seconds => Format == null ? 0 : Interlocked.Read(ref bytes) / (double)Format.AverageBytesPerSecond;

    public static MMDevice GetDevice(string id, DataFlow flow)
    {
        var en = new MMDeviceEnumerator();
        if (!string.IsNullOrEmpty(id))
        {
            try { var d = en.GetDevice(id); if (d.State == DeviceState.Active) return d; } catch { }
        }
        return en.GetDefaultAudioEndpoint(flow, Role.Console);
    }

    public static List<(string id, string name)> ListDevices(DataFlow flow)
    {
        var list = new List<(string, string)>();
        try
        {
            foreach (var d in new MMDeviceEnumerator().EnumerateAudioEndPoints(flow, DeviceState.Active))
                list.Add((d.ID, d.FriendlyName));
        }
        catch { }
        return list;
    }

    public static AudioRec Start(MMDevice dev, bool loopback, string path)
    {
        var r = new AudioRec { Path = path, Name = dev.FriendlyName };
        if (loopback)
        {
            // Loopback produces no data while nothing plays; playing silence keeps the stream going.
            try
            {
                r.silence = new WasapiOut(dev, AudioClientShareMode.Shared, true, 200);
                r.silence.Init(new SilenceProvider(dev.AudioClient.MixFormat));
                r.silence.Play();
            }
            catch (Exception ex) { Log.Write("Could not play silence: " + ex.Message); r.silence = null; }
            r.cap = new WasapiLoopbackCapture(dev);
        }
        else
        {
            r.cap = new WasapiCapture(dev, true, 50);
        }
        r.Format = r.cap.WaveFormat;
        r.writer = new WaveFileWriter(path, r.Format);
        r.cap.DataAvailable += r.OnData;
        r.cap.RecordingStopped += (_, e) =>
        {
            if (e.Exception != null) Log.Write($"Audio capture stopped ({r.Name}): {e.Exception.Message}");
            r.stopped.TrySetResult();
        };
        r.cap.StartRecording();
        Log.Write($"Audio started: {r.Name} {(loopback ? "(system)" : "(microphone)")} {r.Format}");
        return r;
    }

    void OnData(object s, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;
        lock (this)
        {
            if (writer == null) return;
            writer.Write(e.Buffer, 0, e.BytesRecorded);
        }
        Interlocked.Add(ref bytes, e.BytesRecorded);
        if (Format.Encoding == WaveFormatEncoding.IeeeFloat || Format.BitsPerSample == 32 && Format.Encoding == WaveFormatEncoding.Extensible)
        {
            float pk = 0;
            for (int i = 0; i + 3 < e.BytesRecorded; i += 16) { var v = Math.Abs(BitConverter.ToSingle(e.Buffer, i)); if (v > pk) pk = v; }
            Peak = pk;
        }
    }

    public async Task StopAsync()
    {
        try { cap?.StopRecording(); } catch { }
        await Task.WhenAny(stopped.Task, Task.Delay(2000));
        Dispose();
    }

    public void Dispose()
    {
        lock (this) { try { writer?.Dispose(); } catch { } writer = null; }
        try { cap?.Dispose(); } catch { } cap = null;
        try { silence?.Stop(); silence?.Dispose(); } catch { } silence = null;
    }
}

/// <summary>One recording session: video with ffmpeg, microphone + system audio with NAudio.</summary>
public sealed class RecordingSession
{
    readonly Settings s;
    readonly CaptureTarget target;
    Process ff;
    HdrRecorder hdr;
    /// <summary>The video came through the HDR capture (FP16 → GPU conversion).</summary>
    public bool UsedHdrPath { get; private set; }
    readonly StringBuilder ffErr = new();
    AudioRec mic, sys;
    readonly Stopwatch clock = new();
    public Take Take { get; } = new();
    public TimeSpan Elapsed => clock.Elapsed;
    public bool HasMic => mic != null;
    public bool HasSys => sys != null;
    public float MicPeak => mic?.Peak ?? 0;
    public float SysPeak => sys?.Peak ?? 0;
    public string Warning { get; private set; } = "";

    public RecordingSession(Settings settings, CaptureTarget t)
    {
        s = settings; target = t;
        Take.Started = DateTime.Now;
        Take.Dir = Path.Combine(AppPaths.Cache, "takes", Take.Started.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(Take.Dir);
    }

    public bool VideoEnabled => target.Kind != SourceKind.Audio;

    /// <summary>
    /// Starts recording. Without ffmpeg it fails before opening anything; if starting fails anywhere,
    /// the opened audio captures and ffmpeg are closed (nothing keeps writing in the background).
    /// </summary>
    public async Task StartAsync()
    {
        // ffmpeg is needed both for video and for mixing audio on stop: check first
        if (!Ff.Available) throw new Exception(Loc.T("err.noFfmpeg"));
        try { await StartCore(); }
        catch
        {
            hdr?.Dispose(); hdr = null;
            if (ff != null) { try { if (!ff.HasExited) ff.Kill(true); } catch { } ff.Dispose(); ff = null; }
            await StopAudio();
            clock.Stop();
            throw;
        }
    }

    async Task StartCore()
    {
        Log.Write($"Recording starts: {target.Kind} {target.Monitor?.Device} {target.Title}");
        // Start audio first: even if video starts later, everything is aligned to the end time.
        if (s.Mic)
        {
            try { mic = AudioRec.Start(AudioRec.GetDevice(s.MicDevice, DataFlow.Capture), false, Path.Combine(Take.Dir, "mic.wav")); }
            catch (Exception ex) { Warning += Loc.F("warn.micFailed", ex.Message) + "\n"; Log.Write("Could not open the microphone: " + ex); }
        }
        if (s.SysAudio)
        {
            try { sys = AudioRec.Start(AudioRec.GetDevice(s.SysDevice, DataFlow.Render), true, Path.Combine(Take.Dir, "sys.wav")); }
            catch (Exception ex) { Warning += Loc.F("warn.sysFailed", ex.Message) + "\n"; Log.Write("Could not open system audio: " + ex); }
        }

        if (VideoEnabled)
        {
            if (target.Kind == SourceKind.Window)
            {
                if (!Native.IsWindow(target.Hwnd)) throw new Exception(Loc.T("err.windowGone"));
                if (Native.IsIconic(target.Hwnd)) { Native.ShowWindow(target.Hwnd, 9); await Task.Delay(300); }
            }
            Take.Video = Path.Combine(Take.Dir, "video.mkv");
            string lastErr = "";
            // HDR monitor: our own FP16 capture + GPU conversion (Windows would clip the HDR desktop at 80 nits)
            if (!await TryStartHdr())
                foreach (var args in VideoCandidates())
                {
                    if (await TryStartFf(args, null)) break;
                    lock (ffErr) lastErr = ffErr.ToString().Trim();
                }
            if (ff == null) throw new Exception(Loc.T("err.videoFailed") + "\n" + Tail(lastErr, 400));
        }
        else if (mic == null && sys == null)
        {
            throw new Exception(Loc.T("err.noSource"));
        }
        if (!clock.IsRunning) clock.Start();
    }

    /// <summary>Starts one ffmpeg command; true if it is still running after 1.5 s (a bad command exits at once).</summary>
    async Task<bool> TryStartFf(string args, HdrRecorder feeder)
    {
        try { File.Delete(Take.Video); } catch { }
        lock (ffErr) ffErr.Clear();
        Log.Write("recording ffmpeg " + args);
        ff = Ff.StartProcess(Ff.Ffmpeg, args, stdin: true);
        ff.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (ffErr) { ffErr.AppendLine(e.Data); if (ffErr.Length > 8000) ffErr.Remove(0, 4000); } };
        ff.OutputDataReceived += (_, _) => { };
        ff.BeginErrorReadLine(); ff.BeginOutputReadLine();
        try { ff.PriorityClass = ProcessPriorityClass.High; } catch { }
        feeder?.Start();
        clock.Restart();
        await Task.WhenAny(ff.WaitForExitAsync(), Task.Delay(1500));
        if (!ff.HasExited) return true;
        string err; lock (ffErr) err = ffErr.ToString().Trim();
        Log.Write("ffmpeg candidate failed: " + err);
        feeder?.Stop();
        ff.Dispose(); ff = null;
        return false;
    }

    /// <summary>
    /// Records an HDR monitor through HdrRecorder: SDR (NV12, tone-mapped like the screen) by default,
    /// HDR10 (P010 → HEVC Main10, BT.2020 PQ) when "Record HDR" is on. False: use the normal (ddagrab) path.
    /// </summary>
    async Task<bool> TryStartHdr()
    {
        var plan = HdrRecorder.Plan(target);
        if (plan == null) return false;
        int fps = Math.Clamp(s.Fps, 5, 120);
        var encs = new List<string> { EncoderName };
        if (encs[0] != "x264") encs.Add("x264");
        foreach (bool hdr10 in s.RecordHdr ? new[] { true, false } : new[] { false })
            foreach (var enc in encs)
            {
                HdrRecorder rec;
                try { rec = new HdrRecorder(plan.Value.mon, plan.Value.crop, fps, s.DrawMouse, hdr10); }
                catch (Exception ex) { Log.Write("HDR capture not available, using the normal path: " + ex.Message); return false; }
                string head = "-hide_banner -loglevel error -nostats -y";
                string args = $"{head} {rec.InputArgs} {(hdr10 ? Hdr10Args(enc, fps, rec.Width, rec.Height) : PipeArgs(enc, fps, rec.Width, rec.Height))} -an -fps_mode cfr -r {fps} -f matroska {Ff.Q(Take.Video)}";
                if (await TryStartFf(args, rec))
                {
                    hdr = rec; UsedHdrPath = true;
                    Take.Hdr = hdr10; Take.SdrNits = HdrDisplay.Get(plan.Value.mon.Device).SdrWhite * 80;
                    return true;
                }
                rec.Dispose();
            }
        return false;
    }

    static string Rate(int w, int h, int fps)
    {
        double t = Math.Round(Exporter.TargetMbps(w, h, fps, "high") * 1.15, 1);
        return $"-b:v {Ff.F(t)}M -maxrate {Ff.F(t * 1.6)}M -bufsize {Ff.F(t * 2)}M";
    }

    /// <summary>Encoder settings for NV12 frames from the HDR capture (already tone-mapped to SDR, BT.709).</summary>
    static string PipeArgs(string enc, int fps, int w, int h)
    {
        string rate = Rate(w, h, fps);
        string c = enc switch
        {
            "nvenc" => $"-c:v h264_nvenc -preset p4 -tune hq -rc vbr {rate} -spatial-aq 1 -profile:v high -g {fps}",
            "amf" => $"-c:v h264_amf -quality balanced -rc vbr_peak {rate} -g {fps}",
            "qsv" => $"-c:v h264_qsv -preset medium -global_quality 21 {rate} -g {fps}",
            _ => $"-c:v libx264 -preset ultrafast -crf 20 {rate} -g {fps} -pix_fmt yuv420p",
        };
        return c + " -colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv";
    }

    /// <summary>Encoder settings for HDR10: HEVC Main10 with BT.2020 / SMPTE 2084 (PQ) tags.</summary>
    static string Hdr10Args(string enc, int fps, int w, int h)
    {
        string rate = Rate(w, h, fps);
        string c = enc switch
        {
            "nvenc" => $"-c:v hevc_nvenc -preset p4 -tune hq -rc vbr {rate} -spatial-aq 1 -profile:v main10 -g {fps}",
            "amf" => $"-c:v hevc_amf -quality balanced -rc vbr_peak {rate} -profile:v main10 -g {fps}",
            "qsv" => $"-c:v hevc_qsv -preset medium {rate} -profile:v main10 -g {fps}",
            _ => $"-c:v libx265 -preset ultrafast -crf 22 -pix_fmt yuv420p10le -x265-params hdr10=1:repeat-headers=1 -g {fps}",
        };
        return c + " " + Ff.Hdr10Tags;
    }

    static string Tail(string s, int n) => s.Length <= n ? s : "…" + s[^n..];

    string EncoderName
    {
        get
        {
            var e = s.Encoder;
            if (e == "auto")
            {
                if (string.IsNullOrEmpty(s.DetectedEncoder)) { s.DetectedEncoder = Ff.DetectEncoder() ?? ""; s.Save(); }
                e = string.IsNullOrEmpty(s.DetectedEncoder) ? "x264" : s.DetectedEncoder;
            }
            return e;
        }
    }

    /// <summary>
    /// Encoder settings. gpu=true: frames stay on the graphics card (d3d11) and NVENC does the color conversion —
    /// sparing the CPU and PCIe ~900 MB/s of copying at 1440p60.
    /// </summary>
    static string EncArgs(string enc, int fps, bool gpu, int w, int h)
    {
        // Raw recording: slightly above the "High" target (1440p60 ≈ 40 Mbps, peak 64); fast cut copies this file as is.
        double t = Math.Round(Exporter.TargetMbps(w, h, fps, "high") * 1.15, 1);
        string rate = $"-b:v {Ff.F(t)}M -maxrate {Ff.F(t * 1.6)}M -bufsize {Ff.F(t * 2)}M";
        return enc switch
        {
            "nvenc" => $"-c:v h264_nvenc -preset p4 -tune hq -rc vbr {rate} -spatial-aq 1 -profile:v high -g {fps}" + (gpu ? "" : " -pix_fmt yuv420p"),
            "amf" => $"-c:v h264_amf -quality balanced -rc vbr_peak {rate} -g {fps} -pix_fmt yuv420p",
            "qsv" => $"-c:v h264_qsv -preset medium -global_quality 21 {rate} -g {fps} -pix_fmt nv12",
            _ => $"-c:v libx264 -preset ultrafast -crf 20 {rate} -g {fps} -pix_fmt yuv420p",
        };
    }

    /// <summary>
    /// ddagrab chain: capture the monitor at its own refresh rate, reduce to the target fps on the GPU.
    /// (running ddagrab directly at 60 drops frames on a 164 Hz monitor under load: measured 36–45 fps;
    ///  capturing at the monitor rate and reducing to 60 with the fps filter gives 60.0 fps with no gaps even under load.)
    /// </summary>
    string DdaArgs(Native.MonitorInfo m, string extra, string enc, int fps, string mouse, string outp, string head, int w, int h)
    {
        bool gpu = enc == "nvenc";
        int grab = Math.Clamp(Math.Max(m.Hz, fps * 2), fps, 240);
        string chain = $"ddagrab=output_idx={m.DxgiOutput}:framerate={grab}:draw_mouse={mouse}{extra},fps={fps}" + (gpu ? "" : ",hwdownload,format=bgra");
        return $"{head} -init_hw_device d3d11va=dx:{m.DxgiAdapter} -filter_hw_device dx -filter_complex \"{chain}[v]\" -map \"[v]\" {EncArgs(enc, fps, gpu, w, h)} {outp}";
    }

    /// <summary>The monitor that fully contains the area and has a DXGI mapping.</summary>
    static Native.MonitorInfo MonitorFor(Native.RECT r) =>
        Native.ListMonitors().FirstOrDefault(m => m.DxgiAdapter >= 0 && r.Left >= m.Bounds.Left && r.Top >= m.Bounds.Top && r.Right <= m.Bounds.Right && r.Bottom <= m.Bounds.Bottom);

    static string Crop(Native.RECT r, Native.MonitorInfo m) =>
        $":offset_x={r.Left - m.Bounds.Left}:offset_y={r.Top - m.Bounds.Top}:video_size={r.W / 2 * 2}x{r.H / 2 * 2}";

    /// <summary>ffmpeg commands to try: the most efficient path (GPU) first, then fallbacks.</summary>
    IEnumerable<string> VideoCandidates()
    {
        int fps = Math.Clamp(s.Fps, 5, 120);
        string mouse = s.DrawMouse ? "1" : "0";
        string even = "crop=trunc(iw/2)*2:trunc(ih/2)*2";
        string outp = $"-an -fps_mode cfr -f matroska {Ff.Q(Take.Video)}";
        string head = "-hide_banner -loglevel error -nostats -y";
        // gdigrab is slow (cannot reach 60 fps at high resolutions); used only when ddagrab is not possible.
        // (no -thread_queue_size: newer FFmpeg builds only accept it on outputs and refuse to open the input)
        string gdi(string input, string pre = "") => $"{head} -f gdigrab -framerate {fps} -draw_mouse {mouse} {pre}-i {input} -vf \"{even},fps={fps}\"";
        var encs = new List<string> { EncoderName };
        if (encs[0] != "x264") encs.Add("x264");

        foreach (var enc in encs)
        {
            int vw = 2560, vh = 1440;
            switch (target.Kind)
            {
                case SourceKind.Screen when target.Monitor != null: vw = target.Monitor.Bounds.W; vh = target.Monitor.Bounds.H; break;
                case SourceKind.Region: vw = target.Region.W; vh = target.Region.H; break;
                case SourceKind.Window: var b0 = Native.WindowBounds(target.Hwnd); vw = b0.W; vh = b0.H; break;
                default: var v0 = Native.VirtualScreen(); vw = v0.W; vh = v0.H; break;
            }
            string ea = EncArgs(enc, fps, false, vw, vh);
            switch (target.Kind)
            {
                case SourceKind.Screen when target.Monitor != null:
                    var m = target.Monitor;
                    if (m.DxgiAdapter >= 0) yield return DdaArgs(m, "", enc, fps, mouse, outp, head, vw, vh);
                    yield return $"{gdi("desktop", $"-offset_x {m.Bounds.Left} -offset_y {m.Bounds.Top} -video_size {m.Bounds.W}x{m.Bounds.H} ")} {ea} {outp}";
                    break;
                case SourceKind.Region:
                    var rg = target.Region;
                    var rm = target.Monitor ?? MonitorFor(rg);
                    if (rm != null && rm.DxgiAdapter >= 0) yield return DdaArgs(rm, Crop(rg, rm), enc, fps, mouse, outp, head, vw, vh);
                    yield return $"{gdi("desktop", $"-offset_x {rg.Left} -offset_y {rg.Top} -video_size {rg.W / 2 * 2}x{rg.H / 2 * 2} ")} {ea} {outp}";
                    break;
                case SourceKind.Window:
                    // If the window is on one monitor, capture that area on the GPU (60 fps); otherwise gdigrab
                    var wb = Native.WindowBounds(target.Hwnd);
                    var wm = MonitorFor(wb);
                    if (wm != null && wb.W >= 32 && wb.H >= 32) yield return DdaArgs(wm, Crop(wb, wm), enc, fps, mouse, outp, head, vw, vh);
                    yield return $"{gdi($"hwnd={target.Hwnd}")} {ea} {outp}";
                    break;
                default:
                    // With a single monitor "all screens" = that monitor: GPU path
                    var mons = Native.ListMonitors();
                    if (mons.Count == 1 && mons[0].DxgiAdapter >= 0) yield return DdaArgs(mons[0], "", enc, fps, mouse, outp, head, vw, vh);
                    yield return $"{gdi("desktop")} {ea} {outp}";
                    break;
            }
        }
    }
    async Task StopAudio()
    {
        var ts = new List<Task>();
        if (mic != null) ts.Add(mic.StopAsync());
        if (sys != null) ts.Add(sys.StopAsync());
        await Task.WhenAll(ts);
    }

    /// <summary>Stops recording, aligns and mixes the audio to the video and prepares the preview.</summary>
    public async Task<Take> StopAsync(Action<string> status = null)
    {
        clock.Stop();
        // Stop video and audio at the same time: alignment is based on the end time.
        if (hdr != null) hdr.Stop();   // closes ffmpeg's stdin: ffmpeg finishes the file
        else if (ff != null && !ff.HasExited) { try { ff.StandardInput.Write("q"); ff.StandardInput.Flush(); } catch { } }
        await StopAudio();
        if (ff != null)
        {
            await Task.WhenAny(ff.WaitForExitAsync(), Task.Delay(15000));
            if (!ff.HasExited)
            {
                try { ff.Kill(true); } catch { }
            }
            ff.Dispose(); ff = null;
        }
        hdr?.Dispose(); hdr = null;
        status?.Invoke(Loc.T("status.preparing"));

        double dv = 0;
        if (Take.Video != null)
        {
            dv = Ff.ProbeDuration(Take.Video);
            if (dv <= 0.05)
            {
                string e; lock (ffErr) e = ffErr.ToString().Trim();
                throw new Exception(Loc.T("err.videoEmpty") + "\n" + Tail(e, 400));
            }
            (Take.Width, Take.Height) = Ff.ProbeSize(Take.Video);
            Take.Fps = Math.Clamp(s.Fps, 5, 120);
        }

        var tracks = new List<AudioRec>();
        if (mic != null && mic.Seconds > 0.05) tracks.Add(mic);
        if (sys != null && sys.Seconds > 0.05) tracks.Add(sys);
        double total = dv > 0 ? dv : tracks.Select(x => x.Seconds).DefaultIfEmpty(0).Max();
        Take.Duration = total;
        Log.Write($"Durations: video {dv:0.000}, mic {mic?.Seconds:0.000}, sys {sys?.Seconds:0.000}");

        if (tracks.Count > 0)
        {
            Take.Audio = Path.Combine(Take.Dir, "audio.wav");
            var inputs = new StringBuilder();
            var fc = new StringBuilder();
            for (int i = 0; i < tracks.Count; i++)
            {
                inputs.Append($"-i {Ff.Q(tracks[i].Path)} ");
                // Difference between the start of the video and of the audio (aligned at the end)
                double off = dv > 0 ? dv - tracks[i].Seconds : 0;
                string chain = "aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo";
                if (off > 0.005) chain += $",adelay=delays={(int)Math.Round(off * 1000)}:all=1";
                else if (off < -0.005) chain += $",atrim=start={Ff.F(-off)},asetpts=PTS-STARTPTS";
                fc.Append($"[{i}:a]{chain}[a{i}];");
            }
            if (tracks.Count == 2) fc.Append("[a0][a1]amix=inputs=2:duration=longest:normalize=0,alimiter=limit=0.98:level=0[m];");
            else fc.Append("[a0]anull[m];");
            fc.Append($"[m]apad=whole_dur={Ff.F(total)},atrim=0:{Ff.F(total)}[out]");
            var (code, err) = await Ff.RunAsync($"-y {inputs}-filter_complex \"{fc}\" -map \"[out]\" -c:a pcm_s16le {Ff.Q(Take.Audio)}");
            if (code != 0) { Log.Write("Could not mix audio: " + err); Take.Audio = null; }
        }

        if (Take.HasVideo)
        {
            Take.Preview = Path.Combine(Take.Dir, "preview.mp4");
            string a = Take.HasAudio ? $"-i {Ff.Q(Take.Audio)} -map 0:v -map 1:a -c:a aac -b:a 192k" : "-map 0:v";
            var (code, err) = await Ff.RunAsync($"-y -i {Ff.Q(Take.Video)} {a} -c:v copy{(Take.Hdr ? " -tag:v hvc1" : "")} -movflags +faststart {Ff.Q(Take.Preview)}");
            if (code != 0) throw new Exception(Loc.T("err.previewFailed") + " " + Tail(err, 300));
        }
        else if (Take.HasAudio)
        {
            Take.Preview = Take.Audio;
        }
        else throw new Exception(Loc.T("err.noAudioData"));

        // The raw audio files are no longer needed.
        foreach (var f in new[] { mic?.Path, sys?.Path }) if (f != null) try { File.Delete(f); } catch { }
        return Take;
    }

    /// <summary>Cancels the recording and deletes its files.</summary>
    public async Task AbortAsync()
    {
        clock.Stop();
        hdr?.Dispose(); hdr = null;
        if (ff != null && !ff.HasExited) { try { ff.Kill(true); } catch { } }
        await StopAudio();
        await Task.Delay(200);
        try { Directory.Delete(Take.Dir, true); } catch { }
    }

    /// <summary>On exit: deletes every temporary take (nothing is open any more), retrying briefly while files are released.</summary>
    public static void DeleteAllTakes()
    {
        try
        {
            var root = Path.Combine(AppPaths.Cache, "takes");
            if (!Directory.Exists(root)) return;
            foreach (var d in Directory.GetDirectories(root))
                for (int i = 0; i < 10; i++)
                {
                    try { Directory.Delete(d, true); break; }
                    catch { Thread.Sleep(150); }
                }
        }
        catch { }
    }

    public static void CleanupOldTakes()
    {
        try
        {
            var root = Path.Combine(AppPaths.Cache, "takes");
            if (!Directory.Exists(root)) return;
            foreach (var d in Directory.GetDirectories(root))
                if (Directory.GetCreationTime(d) < DateTime.Now.AddDays(-3)) try { Directory.Delete(d, true); } catch { }
        }
        catch { }
    }
}
