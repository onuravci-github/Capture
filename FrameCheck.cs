using System.Globalization;

namespace Capture;

/// <summary>
/// After a recording: how many different frames per second did the screen really show? Looks at up to 10 s from the
/// middle of the video (downscaled, so it is cheap) and measures the difference between neighbouring frames. Repeated
/// frames differ only by codec noise, new frames clearly; the two groups are far apart, so the count is reliable.
/// A game that renders 30 fps and shows 60 with frame generation records as ~30-40 distinct fps, because the generated
/// frames usually never reach Windows' screen capture.
/// </summary>
static class FrameCheck
{
    public sealed record Result(double DistinctFps, double RecordedFps, double MovingShare, double RepeatShare, bool Suspicious);

    /// <summary>Thresholds on the mean absolute difference of the luma (0-255) between neighbouring frames.</summary>
    const double RepeatMax = 0.35, MovingMin = 1.0;

    public static async Task<Result> AnalyzeAsync(string video, double duration, double recordedFps, CancellationToken ct = default)
    {
        if (duration < 3) return null;
        double len = Math.Min(10, duration - 1), start = Math.Max(0, (duration - len) / 2);
        var diffs = new List<double>();
        var args = $"-hide_banner -nostdin -v error -ss {Ff.F(start)} -t {Ff.F(len)} -i {Ff.Q(video)} " +
                   "-vf \"scale=480:-2,format=gray,tblend=all_mode=difference,signalstats,metadata=print:key=lavfi.signalstats.YAVG:file=-\" -f null -";
        using var p = Ff.StartProcess(Ff.Ffmpeg, args);
        try { p.PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal; } catch { }
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        var errTask = p.StandardError.ReadToEndAsync();
        string line;
        while ((line = await p.StandardOutput.ReadLineAsync()) != null)
        {
            int i = line.IndexOf("YAVG=", StringComparison.Ordinal);
            if (i >= 0 && double.TryParse(line.AsSpan(i + 5), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) diffs.Add(d);
        }
        await p.WaitForExitAsync();
        await errTask;
        return Classify(diffs, len, recordedFps);
    }

    /// <summary>Decides from the neighbour differences (public for tests).</summary>
    public static Result Classify(IReadOnlyList<double> diffs, double seconds, double recordedFps)
    {
        if (diffs.Count < 30 || seconds <= 0) return null;
        int repeat = diffs.Count(d => d <= RepeatMax), moving = diffs.Count(d => d >= MovingMin);
        int distinct = diffs.Count - repeat;
        double fps = Math.Max(1, diffs.Count / seconds);
        double distinctFps = Math.Round(distinct / seconds * (recordedFps / fps), 1);
        double mShare = (double)moving / diffs.Count, rShare = (double)repeat / diffs.Count;
        // Only for clearly moving content (a game, a video): most neighbours either repeat or move a lot, and a fair
        // share repeats. A quiet desktop (few changes) is not a frame-rate problem and gets no notice.
        bool suspicious = recordedFps >= 30 && mShare >= 0.3 && rShare >= 0.15 && mShare + rShare >= 0.9 && distinctFps <= recordedFps * 0.75;
        Log.Write($"Frame check: {diffs.Count} neighbours, moving {mShare:P0}, repeated {rShare:P0}, distinct ≈ {distinctFps:0.#} fps of {recordedFps:0}{(suspicious ? " (notice shown)" : "")}");
        return new Result(distinctFps, recordedFps, mShare, rShare, suspicious);
    }
}
