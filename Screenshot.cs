using System.IO;

namespace Capture;

/// <summary>Single-frame PNG screenshot of the chosen source (screen / area / window / all screens).</summary>
public static class Screenshot
{
    static IEnumerable<string> Candidates(CaptureTarget t, bool mouse, string outPath)
    {
        string m = mouse ? "1" : "0";
        string o = $"-frames:v 1 -update 1 {Ff.Q(outPath)}";
        string dda(Native.MonitorInfo mon, string extra) =>
            $"-init_hw_device d3d11va=dx:{mon.DxgiAdapter} -filter_hw_device dx -filter_complex \"ddagrab=output_idx={mon.DxgiOutput}:framerate=10:draw_mouse={m}{extra},hwdownload,format=bgra\" {o}";
        switch (t.Kind)
        {
            case SourceKind.Window:
                yield return $"-f gdigrab -draw_mouse {m} -i hwnd={t.Hwnd} {o}";
                break;
            case SourceKind.Region:
                var r = t.Region;
                if (t.Monitor is { DxgiAdapter: >= 0 } rm)
                    yield return dda(rm, $":offset_x={r.Left - rm.Bounds.Left}:offset_y={r.Top - rm.Bounds.Top}:video_size={r.W}x{r.H}");
                yield return $"-f gdigrab -draw_mouse {m} -offset_x {r.Left} -offset_y {r.Top} -video_size {r.W}x{r.H} -i desktop {o}";
                break;
            case SourceKind.All:
                yield return $"-f gdigrab -draw_mouse {m} -i desktop {o}";
                break;
            default: // Screen (for Audio, the screen under the mouse)
                var mon = t.Kind == SourceKind.Screen && t.Monitor != null ? t.Monitor : Native.MonitorUnderCursor();
                if (mon.DxgiAdapter >= 0) yield return dda(mon, "");
                yield return $"-f gdigrab -draw_mouse {m} -offset_x {mon.Bounds.Left} -offset_y {mon.Bounds.Top} -video_size {mon.Bounds.W}x{mon.Bounds.H} -i desktop {o}";
                break;
        }
    }

    public static async Task CaptureAsync(CaptureTarget t, bool mouse, string outPath)
    {
        if (t.Kind == SourceKind.Window && Native.IsIconic(t.Hwnd)) { Native.ShowWindow(t.Hwnd, 9); await Task.Delay(300); }
        string err = "";
        foreach (var args in Candidates(t, mouse, outPath))
        {
            try { File.Delete(outPath); } catch { }
            var (code, e) = await Ff.RunAsync("-y " + args);
            if (code == 0 && File.Exists(outPath) && new FileInfo(outPath).Length > 0) return;
            err = e;
        }
        throw new Exception(Loc.T("err.shotFailed") + "\n" + (err.Length > 300 ? "…" + err[^300..] : err));
    }
}
