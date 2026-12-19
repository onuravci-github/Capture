using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shell;

namespace Capture;

/// <summary>
/// If ffmpeg is missing (not installed with the app and not on PATH), downloads an official build without asking
/// into the shared %LOCALAPPDATA%\Creaps\ffmpeg\ folder. Capture, Cutline and Alchemy use the same folder.
/// An interrupted download cannot break the shared folder: it is extracted into a temp folder next to it, tested, then moved.
/// </summary>
static class FfmpegSetup
{
    public const string Url = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl-shared.zip";

    /// <summary>Shared download folder (can be overridden with CREAPS_FFMPEG_DIR in tests).</summary>
    public static string SharedDir =>
        Environment.GetEnvironmentVariable("CREAPS_FFMPEG_DIR") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Creaps", "ffmpeg");

    static readonly object Gate = new();
    static Task<bool> running;

    /// <summary>0..1 progress and status text (not on the UI thread).</summary>
    public static event Action<double, string> Progress;
    public static string LastError { get; private set; }
    public static bool IsDownloading { get { lock (Gate) return running != null && !running.IsCompleted; } }

    /// <summary>True at once if ffmpeg is ready; otherwise downloads it (one download at a time). False on failure, never throws.</summary>
    public static Task<bool> EnsureAsync()
    {
        if (Ff.Available) return Task.FromResult(true);
        lock (Gate)
        {
            if (running == null || running.IsCompleted && !running.Result) running = Task.Run(DownloadSafe);
            return running;
        }
    }

    static async Task<bool> DownloadSafe()
    {
        try { return await Download(); }
        catch (Exception ex)
        {
            Log.Write("ffmpeg download failed: " + ex);
            LastError = ex is HttpRequestException or IOException or TaskCanceledException
                ? Loc.T("ffmpeg.errNetwork") : ex.Message;
            return false;
        }
    }

    static Mutex OpenMutex()
    {
        try { return new Mutex(false, @"Global\Creaps.FfmpegDownload"); }
        catch { return new Mutex(false, @"Local\Creaps.FfmpegDownload"); }
    }

    static async Task<bool> Download()
    {
        Report(0, Loc.T("ffmpeg.waiting"));
        using var mtx = OpenMutex();
        bool owned = false;
        try
        {
            // If another Creaps app is downloading, wait for it to finish (up to 30 min)
            try { owned = await Task.Run(() => mtx.WaitOne(TimeSpan.FromMinutes(30))); }
            catch (AbandonedMutexException) { owned = true; }
            Ff.Reset();
            if (Ff.Available) return true;
            if (!owned) throw new IOException("mutex");

            string shared = SharedDir;
            string parent = Path.GetDirectoryName(shared);
            string tmp = shared.TrimEnd('\\') + ".download";
            Directory.CreateDirectory(parent);
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            string zip = Path.Combine(tmp, "ffmpeg.zip");

            Log.Write("Downloading ffmpeg: " + Url);
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("Creaps-Capture/" + Updater.Version);
                using var resp = await http.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead);
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? 0;
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var dst = File.Create(zip);
                var buf = new byte[1 << 16];
                long got = 0; int n; var last = DateTime.MinValue;
                while ((n = await src.ReadAsync(buf)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n));
                    got += n;
                    if ((DateTime.Now - last).TotalMilliseconds > 200)
                    {
                        last = DateTime.Now;
                        double p = total > 0 ? (double)got / total : 0;
                        Report(p * 0.9, Loc.F("ffmpeg.downloading", got / 1048576.0, total / 1048576.0));
                    }
                }
            }

            Report(0.92, Loc.T("ffmpeg.extracting"));
            string outDir = Path.Combine(tmp, "ffmpeg");
            Directory.CreateDirectory(outDir);
            using (var za = ZipFile.OpenRead(zip))
            {
                foreach (var e in za.Entries)
                {
                    var full = e.FullName.Replace('\\', '/');
                    if (!full.Contains("/bin/") || string.IsNullOrEmpty(e.Name)) continue;
                    if (!(e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))) continue;
                    if (e.Name.Equals("ffplay.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    e.ExtractToFile(Path.Combine(outDir, e.Name), true);
                }
            }
            File.Delete(zip);

            // Does it really work?
            var exe = Path.Combine(outDir, "ffmpeg.exe");
            if (!File.Exists(exe) || !File.Exists(Path.Combine(outDir, "ffprobe.exe"))) throw new InvalidDataException(Loc.T("ffmpeg.errArchive"));
            var test = Ff.RunWithTimeout(exe, "-hide_banner -version", 15000);
            if (!test.exited || test.code != 0) throw new InvalidDataException(Loc.T("ffmpeg.errArchive"));

            if (Directory.Exists(shared)) Directory.Delete(shared, true); // incomplete folder without ffmpeg.exe
            Directory.Move(outDir, shared);
            try { Directory.Delete(tmp, true); } catch { }
            Ff.Reset();
            Log.Write("ffmpeg ready: " + Ff.Ffmpeg);
            Report(1, Loc.T("ffmpeg.ready"));
            return File.Exists(Path.Combine(shared, "ffmpeg.exe"));
        }
        finally { if (owned) try { mtx.ReleaseMutex(); } catch { } }
    }

    static void Report(double p, string text) { try { Progress?.Invoke(p, text); } catch { } }

    /// <summary>
    /// Before recording: if ffmpeg is not ready, downloads it while showing a small progress window.
    /// On failure shows a clear message and returns false.
    /// </summary>
    public static async Task<bool> EnsureWithUiAsync(Window owner)
    {
        if (Ff.Available) return true;
        var app = Application.Current;
        var w = new Window
        {
            Title = Loc.T("ffmpeg.title"), Width = 400, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            Style = (Style)app.FindResource("ShellWindow"), Topmost = true, ShowInTaskbar = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Icon = AppIcon.Window,
        };
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 18) };
        root.Children.Add(new TextBlock { Text = Loc.T("ffmpeg.title"), FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        root.Children.Add(new TextBlock { Text = Loc.T("ffmpeg.why"), TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = (Brush)app.FindResource("TextDim") });
        var bar = new ProgressBar { Height = 6, Maximum = 1, Margin = new Thickness(0, 14, 0, 6) };
        var status = new TextBlock { FontSize = 11.5, Foreground = (Brush)app.FindResource("TextFaint"), Text = Loc.T("ffmpeg.waiting") };
        root.Children.Add(bar); root.Children.Add(status);
        w.Content = root;
        WindowChrome.SetWindowChrome(w, new WindowChrome { CaptionHeight = 30, GlassFrameThickness = new Thickness(0), ResizeBorderThickness = new Thickness(0) });
        void On(double p, string t) => w.Dispatcher.BeginInvoke(() => { bar.Value = p; status.Text = t; });
        Progress += On;
        if (!App.Offscreen) w.Show();
        bool ok;
        try { ok = await EnsureAsync(); }
        finally { Progress -= On; w.Close(); }
        if (!ok) Dialog.Show(owner, Loc.T("ffmpeg.failTitle"), Loc.F("ffmpeg.failText", LastError ?? "", SharedDir));
        return ok;
    }
}
