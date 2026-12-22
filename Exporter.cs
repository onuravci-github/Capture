using System.IO;

namespace Capture;

public record FormatInfo(string Id, string Label, bool IsVideo, string Ext) { public override string ToString() => Label; }

public class ExportOptions
{
    public string Format = "mp4";
    public string Quality = "high";   // high | medium | low | copy
    public string Resolution = "orig"; // orig | 1080 | 720 | 480
    public double Start, End;
    public double FramePos;           // PNG: time of the frame to save
    public bool GpuDecode = true;
    public string Encoder = "x264";     // with nvenc (Windows) or vt (Mac, VideoToolbox) export also runs on the graphics chip
}

/// <summary>Trimming + format conversion (ffmpeg).</summary>
public static class Exporter
{
    /// <summary>Format list (labels in the selected language; rebuilt when the language changes).</summary>
    public static FormatInfo[] Formats => new FormatInfo[]
    {
        new("mp4", "MP4  ·  H.264", true, ".mp4"),
        new("mkv", "MKV  ·  H.264", true, ".mkv"),
        new("webm", "WebM  ·  VP9", true, ".webm"),
        new("mov", "MOV  ·  H.264", true, ".mov"),
        new("gif", "GIF  ·  " + Loc.T("fmt.animation"), true, ".gif"),
        new("png", "PNG  ·  " + Loc.T("fmt.thisFrame"), true, ".png"),
        new("mp3", "MP3", false, ".mp3"),
        new("m4a", "M4A  ·  AAC", false, ".m4a"),
        new("wav", "WAV  ·  " + Loc.T("fmt.lossless"), false, ".wav"),
        new("flac", "FLAC  ·  " + Loc.T("fmt.lossless"), false, ".flac"),
        new("ogg", "OGG  ·  Vorbis", false, ".ogg"),
        new("opus", "Opus", false, ".opus"),
    };

    public static FormatInfo Get(string id) => Formats.FirstOrDefault(f => f.Id == id) ?? Formats[0];

    public static string UniquePath(string dir, string name, string ext)
    {
        Directory.CreateDirectory(dir);
#if MAC
        // a Mac allows almost everything, but ':' shows as '/' in Finder, a leading dot hides the file and other systems refuse the rest
        foreach (var c in "/\\:*?\"<>|\0\n\r") name = name.Replace(c, '_');
        name = name.TrimStart('.');
#else
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
#endif
        var p = Path.Combine(dir, name + ext);
        for (int i = 2; File.Exists(p); i++) p = Path.Combine(dir, $"{name} ({i}){ext}");
        return p;
    }

    public static string BuildArgs(Take t, ExportOptions o, string outPath)
    {
        var f = Get(o.Format);
        double len = Math.Max(0.05, o.End - o.Start);
        string ss = $"-ss {Ff.F(o.Start)} -t {Ff.F(len)}";
        string q = o.Quality;
        if (q == "copy" && o.Resolution != "orig") q = "high"; // cannot copy when the scale changes
        var a = new List<string> { "-y" };

        if (f.Id == "png")
        {
            if (!t.HasVideo) throw new Exception(Loc.T("err.noVideo"));
            // Single frame at the playback position, lossless PNG
            double at = Math.Clamp(o.FramePos, 0, Math.Max(0, t.Duration - 0.05));
            string sc = o.Resolution switch
            {
                "1080" => "scale=-2:'min(1080,ih)':flags=lanczos",
                "720" => "scale=-2:'min(720,ih)':flags=lanczos",
                "480" => "scale=-2:'min(480,ih)':flags=lanczos",
                _ => null,
            };
            // HDR10 recording: a PNG is SDR, so tone-map it the way the screen showed it
            var vf = new[] { t.Hdr ? Ff.ToneMap(t.SdrNits) : null, sc }.Where(x => x != null).ToList();
            string vfa = vf.Count > 0 ? $" -vf \"{string.Join(",", vf)}\"" : "";
            return $"-y -ss {Ff.F(at)} -i {Ff.Q(t.Video)} -map 0:v:0 -frames:v 1 -update 1{vfa} {Ff.Q(outPath)}";
        }

        if (f.IsVideo)
        {
            if (!t.HasVideo) throw new Exception(Loc.T("err.noVideoPickAudio"));
            bool copy = q == "copy" && f.Id is "mp4" or "mkv" or "mov";
            // Video: preview mp4 (copy of the raw h264). Audio: the aligned wav.
            a.Add($"{ss} -i {Ff.Q(t.Video)}");
            bool aud = t.HasAudio && f.Id != "gif";
            if (aud) a.Add($"{ss} -i {Ff.Q(t.Audio)}");
            if (f.Id != "gif") a.Add("-map 0:v:0");
            if (aud) a.Add("-map 1:a:0");

            string scale = o.Resolution switch
            {
                "1080" => "scale=-2:'min(1080,ih)'",
                "720" => "scale=-2:'min(720,ih)'",
                "480" => "scale=-2:'min(480,ih)'",
                _ => null,
            };

            if (f.Id == "gif")
            {
                int fps = q == "high" ? 20 : q == "medium" ? 15 : 10;
                int w = o.Resolution switch { "1080" => 1080, "720" => 720, "480" => 480, _ => q == "high" ? 960 : q == "medium" ? 720 : 480 };
                a.Add($"-filter_complex \"[0:v]{(t.Hdr ? Ff.ToneMap(t.SdrNits) + "," : "")}fps={fps},scale='min({w},iw)':-2:flags=lanczos,split[x][y];[x]palettegen=stats_mode=diff[p];[y][p]paletteuse=dither=sierra2_4a[g]\" -map \"[g]\"");
                a.Add("-loop 0");
            }
            else if (copy)
            {
                // Fast: video is not re-encoded (no quality loss, takes seconds).
                // The start is snapped to the previous keyframe in ExportAsync; audio is cut at the same point.
                // Just above the keyframe time: rounding must not fall back to the previous keyframe (one extra GOP)
                string ks = Ff.F(Math.Ceiling((o.Start + 0.0005) * 1000) / 1000);
                a[1] = $"-ss {ks} -i {Ff.Q(t.Video)}";
                if (aud) a[2] = $"-ss {ks} -i {Ff.Q(t.Audio)}";
                a.Add($"-t {Ff.F(len)} -c:v copy -avoid_negative_ts make_zero");
                if (t.Hdr && f.Id is "mp4" or "mov") a.Add("-tag:v hvc1");
                if (aud) a.Add(f.Id == "mkv" ? "-c:a flac" : "-c:a aac -b:a 256k");
            }
            else if (f.Id == "webm")
            {
                int crf = q == "high" ? 30 : q == "medium" ? 35 : 41;
                if (scale != null) a.Add($"-vf \"{scale}\"");
                // HDR10 recording: VP9 profile 2 (10-bit) keeps it HDR
                a.Add(t.Hdr
                    ? $"-c:v libvpx-vp9 -crf {crf} -b:v 0 -deadline good -cpu-used 4 -row-mt 1 -profile:v 2 -pix_fmt yuv420p10le {Ff.Hdr10Tags}"
                    : $"-c:v libvpx-vp9 -crf {crf} -b:v 0 -deadline good -cpu-used 4 -row-mt 1 -pix_fmt yuv420p");
                if (aud) a.Add($"-c:a libopus -b:a {(q == "low" ? "96k" : "160k")}");
            }
            else
            {
                // Target bitrate by output resolution × fps (at 1440p60: High 35, Medium 18, Low 9 Mbps)
                int oh = o.Resolution switch { "1080" => Math.Min(1080, t.Height), "720" => Math.Min(720, t.Height), "480" => Math.Min(480, t.Height), _ => t.Height };
                int ow = t.Height > 0 ? (int)Math.Round(t.Width * (double)oh / t.Height) : t.Width;
                double mbps = TargetMbps(ow, oh, t.Fps, q);
                string rate = $"-b:v {Ff.F(mbps)}M -maxrate {Ff.F(mbps * 1.5)}M -bufsize {Ff.F(mbps * 2)}M";
                if (t.Hdr)
                {
                    // HDR10 recording stays HDR10: HEVC Main10 with the same tags (decoded on the CPU)
                    if (scale != null) a.Add($"-vf \"{scale}\"");
                    int crf = q == "high" ? 20 : q == "medium" ? 24 : 28;
                    a.Add(o.Encoder == "nvenc"
                        ? $"-c:v hevc_nvenc -preset p4 -rc vbr {rate} -spatial-aq 1 -profile:v main10 -pix_fmt p010le {Ff.Hdr10Tags}"
                        : $"-c:v libx265 -preset fast -crf {crf} -pix_fmt yuv420p10le -x265-params hdr10=1:repeat-headers=1 {Ff.Hdr10Tags}");
                    if (f.Id is "mp4" or "mov") a.Add("-tag:v hvc1");
                }
                else if (o.Encoder == "nvenc")
                {
                    // p4 + spatial AQ: same quality as p5/hq (SSIM 0.974), ~2-3x faster. Plain VBR: bitrate lands on target.
                    if (o.GpuDecode)
                    {
                        // Decode + scale + encode entirely on the graphics card: frames never go to the CPU
                        a[1] = $"-hwaccel cuda -hwaccel_output_format cuda {ss} -i {Ff.Q(t.Video)}";
                        if (scale != null && oh != t.Height) a.Add($"-vf scale_cuda=-2:{oh}");
                        a.Add($"-c:v h264_nvenc -preset p4 -rc vbr {rate} -spatial-aq 1 -profile:v high");
                    }
                    else
                    {
                        if (scale != null) a.Add($"-vf \"{scale}\"");
                        a.Add($"-c:v h264_nvenc -preset p4 -rc vbr {rate} -spatial-aq 1 -profile:v high -pix_fmt yuv420p");
                    }
                }
                else if (o.Encoder == "vt")
                {
                    // Mac: Apple's media engine (VideoToolbox)
                    if (scale != null) a.Add($"-vf \"{scale}\"");
                    a.Add($"-c:v h264_videotoolbox -allow_sw 1 -b:v {Ff.F(mbps)}M -profile:v high -g {(int)Math.Max(1, t.Fps) * 2} -pix_fmt yuv420p");
                }
                else
                {
                    if (scale != null) a.Add($"-vf \"{scale}\"");
                    int crf = q == "high" ? 20 : q == "medium" ? 23 : 27;
                    a.Add($"-c:v libx264 -preset veryfast -crf {crf} {rate} -pix_fmt yuv420p");
                }
                if (aud) a.Add($"-c:a aac -b:a {(q == "high" ? "256k" : q == "medium" ? "192k" : "128k")}");
            }
            if (f.Id is "mp4" or "mov") a.Add("-movflags +faststart");
        }
        else
        {
            if (!t.HasAudio) throw new Exception(Loc.T("err.noAudioPickVideo"));
            a.Add($"{ss} -i {Ff.Q(t.Audio)} -map 0:a:0");
            string br(string hi, string md, string lo) => q == "high" || q == "copy" ? hi : q == "medium" ? md : lo;
            a.Add(f.Id switch
            {
                "mp3" => $"-c:a libmp3lame -b:a {br("320k", "192k", "128k")}",
                "m4a" => $"-c:a aac -b:a {br("256k", "192k", "128k")}",
                "wav" => "-c:a pcm_s16le",
                "flac" => "-c:a flac -compression_level 5",
                "ogg" => $"-c:a libvorbis -q:a {br("8", "5", "3")}",
                "opus" => $"-c:a libopus -b:a {br("192k", "128k", "96k")}",
                _ => "",
            });
            if (f.Id == "m4a") a.Add("-movflags +faststart");
        }
        a.Add(Ff.Q(outPath));
        return string.Join(" ", a);
    }

    /// <summary>Target video bitrate (Mbps): for 2560×1440@60 High 35 / Medium 18 / Low 9; scaled by pixels×fps.</summary>
    public static double TargetMbps(int w, int h, double fps, string q)
    {
        double baseM = q == "medium" ? 18 : q == "low" ? 9 : 35;
        double load = Math.Max(1, (double)w * h * Math.Max(1, fps)) / (2560.0 * 1440 * 60);
        return Math.Round(Math.Max(1.5, baseM * Math.Pow(load, 0.8)), 1);
    }

    /// <summary>Keyframe times of the video (for fast cutting).</summary>
    public static async Task<List<double>> KeyframesAsync(string video)
    {
        var list = new List<double>();
        await Task.Run(() =>
        {
            try
            {
                using var p = Ff.StartProcess(Ff.Ffprobe, $"-v error -select_streams v:0 -skip_frame nokey -show_entries frame=pts_time -of csv=p=0 {Ff.Q(video)}");
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                    if (double.TryParse(line.Trim().TrimEnd(','), System.Globalization.NumberStyles.Float, Ff.Inv, out var v)) list.Add(v);
                p.WaitForExit(30000);
            }
            catch { }
        });
        list.Sort();
        return list;
    }

    /// <summary>The keyframe the start actually snaps to in a fast cut.</summary>
    public static double SnapStart(List<double> keys, double start)
    {
        if (keys == null || keys.Count == 0) return start;
        double best = keys[0];
        foreach (var k in keys) { if (k <= start + 0.001) best = k; else break; }
        return best;
    }

    public static async Task ExportAsync(Take t, ExportOptions o, string outPath, Action<double> progress = null, CancellationToken ct = default)
    {
        var f = Get(o.Format);
        if (o.Quality == "copy" && o.Resolution == "orig" && f.Id is "mp4" or "mkv" or "mov" && t.HasVideo)
        {
            // Fast cut: snap the start to the previous keyframe (the end stays)
            var keys = t.Keyframes ??= await KeyframesAsync(t.Video);
            double s0 = SnapStart(keys, o.Start);
            if (Math.Abs(s0 - o.Start) > 0.0005) Log.Write($"Fast cut: start {o.Start:0.000} → keyframe {s0:0.000}");
            o.Start = s0;
        }
        double len = Math.Max(0.05, o.End - o.Start);
        var args = BuildArgs(t, o, outPath);
        var (code, err) = await Ff.RunAsync(args, sec => progress?.Invoke(Math.Clamp(sec / len, 0, 1)), ct);
        if (code != 0 && o.Encoder == "nvenc" && o.GpuDecode && f.IsVideo && o.Quality != "copy")
        {
            // If GPU decoding failed, decode on the CPU and still encode with NVENC
            Log.Write("GPU decoding failed, decoding on the CPU: " + err);
            o.GpuDecode = false;
            (code, err) = await Ff.RunAsync(BuildArgs(t, o, outPath), sec => progress?.Invoke(Math.Clamp(sec / len, 0, 1)), ct);
        }
        if (code != 0 && o.Encoder == "vt" && f.IsVideo && o.Quality != "copy")
        {
            Log.Write("VideoToolbox failed, encoding on the processor: " + err);
            o.Encoder = "x264";
            (code, err) = await Ff.RunAsync(BuildArgs(t, o, outPath), sec => progress?.Invoke(Math.Clamp(sec / len, 0, 1)), ct);
        }
        if (code != 0)
        {
            try { File.Delete(outPath); } catch { }
            throw new Exception(Loc.T("err.exportFailed") + "\n" + (err.Length > 500 ? "…" + err[^500..] : err));
        }
    }
}
