using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace Capture;

/// <summary>Helpers to find and run ffmpeg / ffprobe.</summary>
static class Ff
{
    static string _ffmpeg, _ffprobe;
    public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

#if MAC
    const string Exe = "";
    /// <summary>
    /// Search order: Capture.app/Contents/Helpers → next to the program (development) → PATH and the Homebrew folders, which an
    /// app started from Finder does not have on its PATH. Null if not found.
    /// </summary>
    static string Find(string exe)
    {
        var dirs = new List<string> { Path.Combine(AppContext.BaseDirectory, "..", "Helpers"), Path.Combine(AppContext.BaseDirectory, "ffmpeg") };
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        dirs.Add("/opt/homebrew/bin"); dirs.Add("/usr/local/bin");
        foreach (var d in dirs)
            foreach (var name in OperatingSystem.IsWindows() ? new[] { exe + ".exe" } : new[] { exe })   // .exe: the development preview
                try { var p = Path.Combine(d, name); if (File.Exists(p)) return Path.GetFullPath(p); } catch { }
        return null;
    }
#else
    const string Exe = ".exe";
    /// <summary>
    /// Search order: app folder ffmpeg\ → %LOCALAPPDATA%\Creaps\ffmpeg\ (shared download folder of Capture, Cutline
    /// and Alchemy) → PATH. Null if not found.
    /// </summary>
    static string Find(string exe)
    {
        var cands = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", exe),
            Path.Combine(FfmpegSetup.SharedDir, exe),
        };
        foreach (var c in cands) if (File.Exists(c)) return Path.GetFullPath(c);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { var p = Path.Combine(dir.Trim().Trim('"'), exe); if (File.Exists(p)) return p; } catch { }
        }
        return null;
    }
#endif

    public static string Ffmpeg => _ffmpeg ??= Find("ffmpeg" + Exe) ?? "ffmpeg" + Exe;
    public static string Ffprobe => _ffprobe ??= Find("ffprobe" + Exe) ?? "ffprobe" + Exe;

    /// <summary>Do ffmpeg and ffprobe actually exist?</summary>
    public static bool Available => !TestMissing && File.Exists(Ffmpeg) && File.Exists(Ffprobe);

#if LOCAL_TESTS
    /// <summary>Tests only: behave as if ffmpeg were missing.</summary>
    internal static bool TestMissing;
#else
    const bool TestMissing = false;
#endif

    /// <summary>Search again after a download.</summary>
    public static void Reset() { _ffmpeg = null; _ffprobe = null; }

#if MAC
    /// <summary>A path as one command-line argument. Mac file names may contain quotes and backslashes: escaped the way .NET splits arguments.</summary>
    public static string Q(string path)
    {
        var sb = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in path)
        {
            if (c == '\\') { slashes++; continue; }
            sb.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }
#else
    public static string Q(string path) => "\"" + path + "\"";
#endif

    /// <summary>Color tags of an HDR10 video stream.</summary>
    public const string Hdr10Tags = "-color_primaries bt2020 -color_trc smpte2084 -colorspace bt2020nc -color_range tv";

    /// <summary>
    /// HDR10 → SDR filter for exports and thumbnails (CPU, zimg): the display's SDR white becomes 1.0, highlights roll off
    /// (mobius keeps everything below 80% linear and compresses above), BT.709 out.
    /// </summary>
    public static string ToneMap(double sdrNits) =>
        $"zscale=t=linear:npl={F(Math.Clamp(sdrNits, 80, 500))},format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=mobius:param=0.8:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p";
    public static string F(double v) => v.ToString("0.###", Inv);

    public static Process StartProcess(string exe, string args, bool stdin = false)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = stdin,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8,
        };
        return Process.Start(psi);
    }

    /// <summary>Runs ffmpeg; reports progress (seconds) via -progress.</summary>
    public static async Task<(int code, string err)> RunAsync(string args, Action<double> progress = null, CancellationToken ct = default)
    {
        Log.Write("ffmpeg " + args);
        using var p = StartProcess(Ffmpeg, "-hide_banner -nostdin -loglevel error -progress pipe:1 -nostats " + args);
        var err = new StringBuilder();
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null || progress == null) return;
            if (e.Data.StartsWith("out_time_us=") && long.TryParse(e.Data.AsSpan(12), out var us)) progress(us / 1e6);
        };
        p.BeginErrorReadLine(); p.BeginOutputReadLine();
        using (ct.Register(() => { try { p.Kill(true); } catch { } }))
            await p.WaitForExitAsync();
        ct.ThrowIfCancellationRequested();
        string e2; lock (err) e2 = err.ToString().Trim();
        if (p.ExitCode != 0) Log.Write($"ffmpeg exit {p.ExitCode}: {e2}");
        return (p.ExitCode, e2);
    }

    /// <summary>Runs a short command; output is read in the background so the timeout really works.</summary>
    public static (bool exited, int code, string stdout, string stderr) RunWithTimeout(string exe, string args, int timeoutMs)
    {
        using var p = StartProcess(exe, args);
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch { }
            return (false, -1, "", "");
        }
        p.WaitForExit(); // until the redirected streams are drained
        return (true, p.ExitCode, outTask.Result, errTask.Result);
    }

    public static double ProbeDuration(string path)
    {
        try
        {
            var r = RunWithTimeout(Ffprobe, $"-v error -show_entries format=duration -of default=nw=1:nk=1 {Q(path)}", 15000);
            return double.TryParse(r.stdout.Trim(), NumberStyles.Float, Inv, out var d) ? d : 0;
        }
        catch { return 0; }
    }

    public static (int w, int h) ProbeSize(string path)
    {
        try
        {
            var r = RunWithTimeout(Ffprobe, $"-v error -select_streams v:0 -show_entries stream=width,height -of csv=p=0:s=x {Q(path)}", 15000);
            var s = r.stdout.Trim().Split('x');
            return (int.Parse(s[0]), int.Parse(s[1]));
        }
        catch { return (0, 0); }
    }

    /// <summary>
    /// Finds a usable hardware H.264 encoder (nvenc → amf → qsv → x264). Each attempt takes at most 8 s.
    /// Returns null without ffmpeg (so nothing is saved and it is retried once ffmpeg is there).
    /// </summary>
    public static string DetectEncoder(int timeoutMs = 8000)
    {
        if (!Available) return null;
#if MAC
        foreach (var (name, codec) in new[] { ("vt", "h264_videotoolbox") })
#else
        foreach (var (name, codec) in new[] { ("nvenc", "h264_nvenc"), ("amf", "h264_amf"), ("qsv", "h264_qsv") })
#endif
        {
            try
            {
                var sw = Stopwatch.StartNew();
                var r = RunWithTimeout(Ffmpeg, $"-hide_banner -loglevel error -f lavfi -i color=c=black:s=256x256:r=30 -frames:v 3 -c:v {codec} -f null -", timeoutMs);
                Log.Write($"Encoder probe {codec}: {(r.exited ? "exit " + r.code : "timeout")} ({sw.ElapsedMilliseconds} ms)");
                if (r.exited && r.code == 0) return name;
            }
            catch (Exception ex) { Log.Write($"Encoder probe {codec}: {ex.Message}"); }
        }
        return "x264";
    }
}

static class Log
{
    static readonly object L = new();
    public static string PathName => Path.Combine(AppPaths.Data, "log.txt");
    public static void Write(string s)
    {
        try
        {
            lock (L)
            {
                var fi = new FileInfo(PathName);
                if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
                File.AppendAllText(PathName, $"[{DateTime.Now:HH:mm:ss.fff}] {s}\r\n");
            }
        }
        catch { }
    }
}
