using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Capture;

/// <summary>
/// Plays a recording: ffmpeg decodes small pictures into a pipe, the Mac's own player gives the sound and the clock.
/// Avalonia has no free video control; this one also works in the self-tests on any system (there without sound).
/// </summary>
public sealed class Player : Control, IDisposable
{
    const int Fps = 30;
    readonly Take take;
    readonly int w, h;
    readonly WriteableBitmap picture;
    MacNative.SoundPlayer sound;
    readonly Stopwatch clock = new();
    double from;             // position when the clock started
    int run;                 // counts up with every play/pause/seek: older decoders stop
    Process decoder;
    double? wanted; bool grabbing;

    public bool Playing { get; private set; }
    public int FramesShown { get; private set; }

    public Player(Take t)
    {
        take = t;
        if (t.HasVideo && t.Width > 0 && t.Height > 0)
        {
            double k = Math.Min(1, Math.Min(1280.0 / t.Width, 800.0 / t.Height));
            w = Math.Max(2, (int)(t.Width * k) / 2 * 2); h = Math.Max(2, (int)(t.Height * k) / 2 * 2);
            picture = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }
        if (t.HasAudio) sound = new MacNative.SoundPlayer(t.Audio);
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
    }

    /// <summary>Seconds. While playing with sound, the sound's own clock.</summary>
    public double Position => !Playing ? from : clock.IsRunning ? Math.Min(take.Duration, sound is { Playing: true } s ? s.Position : from + clock.Elapsed.TotalSeconds) : from;

    public override void Render(DrawingContext dc)
    {
        dc.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (picture == null || FramesShown == 0) return;
        double k = Math.Min(Bounds.Width / w, Bounds.Height / h);
        dc.DrawImage(picture, new Rect((Bounds.Width - w * k) / 2, (Bounds.Height - h * k) / 2, w * k, h * k));
    }

    void Show(byte[] frame)
    {
        using (var b = picture.Lock())
            for (int y = 0; y < h; y++) Marshal.Copy(frame, y * w * 4, b.Address + y * b.RowBytes, w * 4);
        FramesShown++;
        InvalidateVisual();
    }

    void StopDecoder() { run++; var d = decoder; decoder = null; if (d != null) try { if (!d.HasExited) d.Kill(); } catch { } }

    public void Play(double at)
    {
        StopDecoder();
        from = Math.Clamp(at, 0, take.Duration); Playing = true; clock.Reset();
        if (picture == null) { StartClock(); return; }
        int me = run; double start = from;
        _ = Task.Run(() => Decode(start, me));
    }

    void StartClock() { if (sound != null) { sound.Position = from; sound.Play(); } clock.Restart(); }

    public void Pause()
    {
        if (!Playing) return;
        double at = Position;
        StopDecoder(); sound?.Pause(); clock.Reset();
        Playing = false; from = at;
    }

    string Input(double at) => $"-hide_banner -nostdin -v error {(OperatingSystem.IsMacOS() ? "-hwaccel videotoolbox " : "")}-ss {Ff.F(at)} -i {Ff.Q(take.Video)} -map 0:v:0 -an";

    static bool Fill(Stream s, byte[] buffer)
    {
        int got = 0;
        while (got < buffer.Length) { int n = s.Read(buffer, got, buffer.Length - got); if (n <= 0) return false; got += n; }
        return true;
    }

    /// <summary>On a worker thread: shows each picture when the clock reaches it, skips it when it is late.</summary>
    void Decode(double start, int me)
    {
        try
        {
            using var p = Ff.StartProcess(Ff.Ffmpeg, $"{Input(start)} -vf fps={Fps},scale={w}:{h}:flags=fast_bilinear,format=bgra -f rawvideo pipe:1");
            var err = p.StandardError.ReadToEndAsync();
            Dispatcher.UIThread.Invoke(() => { if (me == run) decoder = p; });
            var frame = new byte[w * h * 4];
            for (int n = 0; me == Volatile.Read(ref run) && Fill(p.StandardOutput.BaseStream, frame); n++)
            {
                double due = start + n / (double)Fps;
                while (n > 0 && me == Volatile.Read(ref run) && Position < due - 0.004) Thread.Sleep(3);
                if (n > 0 && Position > due + 0.12) continue;
                Dispatcher.UIThread.Invoke(() => { if (me != run) return; Show(frame); if (n == 0) StartClock(); });
            }
            try { if (!p.HasExited) p.Kill(); } catch { }
            var text = err.Result.Trim();
            if (text.Length > 0 && me == Volatile.Read(ref run)) Log.Write("Player: " + text);
        }
        catch (Exception e) when (e is TaskCanceledException or IOException or InvalidOperationException) { }
        catch (Exception e) { Log.Write("Player: " + e.Message); }
        // no picture at all: still let the time run, so that the end is reached
        Dispatcher.UIThread.Post(() => { if (me == run && Playing && !clock.IsRunning) StartClock(); });
    }

    /// <summary>Shows the picture at a position (paused). While dragging only the newest position is decoded.</summary>
    public async void Seek(double at)
    {
        Pause();
        from = Math.Clamp(at, 0, take.Duration);
        if (picture == null) return;
        wanted = from;
        if (grabbing) return;
        grabbing = true;
        try
        {
            while (wanted is { } t)
            {
                wanted = null;
                int me = run;
                var frame = await Task.Run(() => Grab(Math.Min(t, Math.Max(0, take.Duration - 1.5 / Math.Max(1, take.Fps)))));
                if (frame != null && me == run && !Playing) Show(frame);
            }
        }
        catch (Exception e) { Log.Write("Player: " + e.Message); }
        finally { grabbing = false; }
    }

    byte[] Grab(double at)
    {
        using var p = Ff.StartProcess(Ff.Ffmpeg, $"{Input(at)} -frames:v 1 -vf scale={w}:{h}:flags=fast_bilinear,format=bgra -f rawvideo pipe:1");
        var err = p.StandardError.ReadToEndAsync();
        var frame = new byte[w * h * 4];
        bool ok = Fill(p.StandardOutput.BaseStream, frame);
        if (!p.WaitForExit(5000)) try { p.Kill(); } catch { }
        if (!ok) Log.Write($"Player: no picture at {at:0.000} {err.Result.Trim()}");
        return ok ? frame : null;
    }

    public void Dispose() { Pause(); StopDecoder(); wanted = null; sound?.Dispose(); sound = null; }
}
