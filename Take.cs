using System.IO;
using System.Text;

namespace Capture;

public enum SourceKind { All, Screen, Window, Region, Audio }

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

/// <summary>The temporary files of recordings: mixing the sound to the video's timeline and cleaning up (both systems).</summary>
public static class TakeFiles
{
    /// <summary>
    /// Mixes the recorded tracks into one 48 kHz stereo wav of exactly <paramref name="total"/> seconds. delay: how much later than
    /// the video (s) the track starts; negative = it started earlier. Null if ffmpeg failed.
    /// </summary>
    public static async Task<string> MixAsync(string dir, IReadOnlyList<(string path, double delay)> tracks, double total)
    {
        var output = Path.Combine(dir, "audio.wav");
        var inputs = new StringBuilder();
        var fc = new StringBuilder();
        for (int i = 0; i < tracks.Count; i++)
        {
            inputs.Append($"-i {Ff.Q(tracks[i].path)} ");
            double off = tracks[i].delay;
            string chain = "aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo";
            if (off > 0.005) chain += $",adelay=delays={(int)Math.Round(off * 1000)}:all=1";
            else if (off < -0.005) chain += $",atrim=start={Ff.F(-off)},asetpts=PTS-STARTPTS";
            fc.Append($"[{i}:a]{chain}[a{i}];");
        }
        if (tracks.Count == 2) fc.Append("[a0][a1]amix=inputs=2:duration=longest:normalize=0,alimiter=limit=0.98:level=0[m];");
        else fc.Append("[a0]anull[m];");
        fc.Append($"[m]apad=whole_dur={Ff.F(total)},atrim=0:{Ff.F(total)}[out]");
        var (code, err) = await Ff.RunAsync($"-y {inputs}-filter_complex \"{fc}\" -map \"[out]\" -c:a pcm_s16le {Ff.Q(output)}");
        if (code == 0) return output;
        Log.Write("Could not mix audio: " + err);
        return null;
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
