using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Capture;

/// <summary>Minimal panel after recording: preview, trim start/end, choose a format, save.</summary>
public partial class ReviewWindow : Window
{
    readonly Take take;
    Settings S => App.Me.S;
    double dur, start, end, pos;
    bool playing, loading = true, exporting, savedAny;
    string lastSaved;
    enum Drag { None, In, Out, Head }
    Drag drag;
    readonly DispatcherTimer timer;
    CancellationTokenSource cts;
    public bool NoConfirm;

    public ReviewWindow(Take t)
    {
        InitializeComponent();
        take = t;
        Logo.Source = AppIcon.Logo;
        Icon = AppIcon.Window;
        dur = Math.Max(0.1, t.Duration);
        start = 0; end = dur;
        InfoText.Text = (t.HasVideo ? $"{t.Width}×{t.Height}  ·  " : Loc.T("review.audio") + "  ·  ") + Fmt(dur) + (t.HasVideo && !t.HasAudio ? "  ·  " + Loc.T("review.silent") : "");
        NameBox.Text = t.DefaultName;

        var fmts = Exporter.Formats.Where(f => t.HasVideo || !f.IsVideo).Where(f => t.HasAudio || f.IsVideo).ToList();
        FormatCombo.ItemsSource = fmts;
        string want = t.HasVideo ? S.VideoFormat : S.AudioFormat;
        FormatCombo.SelectedItem = fmts.FirstOrDefault(f => f.Id == want) ?? fmts[0];
        Select(QualityCombo, S.Quality);
        Select(ResCombo, S.Resolution);
        loading = false;
        UpdateOptionVisibility();

        if (!t.HasVideo) { AudioArt.Visibility = Visibility.Visible; }
        Player.Source = new Uri(t.Preview);
        Player.Volume = 1;
        Player.Play(); Player.Pause(); // load the first frame

        timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
        timer.Tick += (_, _) => OnTimer();
        Loaded += (_, _) => { Layout(); _ = MakeThumbs(); _ = CheckFrames(); };
        StatusText.Text = Loc.F("review.folder", S.OutputDir);
        SetupCutlineButton();
    }

    static void Select(ComboBox c, string tag)
    {
        foreach (ComboBoxItem it in c.Items) if ((string)it.Tag == tag) { c.SelectedItem = it; return; }
        c.SelectedIndex = 0;
    }

    static string TagOf(ComboBox c) => (c.SelectedItem as ComboBoxItem)?.Tag as string;

    static string Fmt(double s)
    {
        if (s < 0) s = 0;
        var t = TimeSpan.FromSeconds(s);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.f") : t.ToString(@"mm\:ss\.f");
    }

    // ---------- Thumbnails / waveform ----------
    async Task MakeThumbs()
    {
        var dir = take.Dir;
        try
        {
            if (take.HasVideo)
            {
                var strip = Path.Combine(dir, "strip.jpg");
                int n = 14;
                double fps = n / dur;
                await Ff.RunAsync($"-y -i {Ff.Q(take.Video)} -vf \"{(take.Hdr ? Ff.ToneMap(take.SdrNits) + "," : "")}fps={Ff.F(fps)},scale=-2:72,tile={n}x1\" -frames:v 1 -q:v 4 {Ff.Q(strip)}");
                if (File.Exists(strip)) Strip.Source = LoadImg(strip);
            }
            if (take.HasAudio)
            {
                var wave = Path.Combine(dir, "wave.png");
                string col = take.HasVideo ? "0xFFFFFFB0" : "0x9A7BFF";
                int h = take.HasVideo ? 40 : 160;
                await Ff.RunAsync($"-y -i {Ff.Q(take.Audio)} -filter_complex \"aformat=channel_layouts=mono,compand=gain=4,showwavespic=s=1400x{h}:colors={col}\" -frames:v 1 {Ff.Q(wave)}");
                if (File.Exists(wave))
                {
                    var img = LoadImg(wave);
                    Wave.Source = img;
                    if (take.HasVideo) { Wave.Height = 26; Wave.VerticalAlignment = VerticalAlignment.Bottom; Wave.Opacity = 0.6; }
                    else BigWave.Source = img;
                }
            }
        }
        catch (Exception ex) { Log.Write("Thumbnail: " + ex.Message); }
    }

    // ---------- Distinct frames ----------
    readonly CancellationTokenSource frameCheck = new();

    /// <summary>In the background: if the screen showed far fewer distinct frames than recorded, say so honestly.</summary>
    async Task CheckFrames()
    {
        if (!take.HasVideo) return;
        try
        {
            var r = await FrameCheck.AnalyzeAsync(take.Video, take.Duration, take.Fps, frameCheck.Token);
            if (r?.Suspicious != true || !IsLoaded) return;
            FrameNoteText.Text = Loc.F("review.frameNote", Math.Round(r.DistinctFps), Math.Round(r.RecordedFps));
            FrameNote.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Write("Frame check: " + ex.Message); }
    }

    static BitmapImage LoadImg(string p)
    {
        var b = new BitmapImage();
        b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.UriSource = new Uri(p); b.EndInit(); b.Freeze();
        return b;
    }

    // ---------- Playback ----------
    void Player_Opened(object s, RoutedEventArgs e)
    {
        if (Player.NaturalDuration.HasTimeSpan && Math.Abs(Player.NaturalDuration.TimeSpan.TotalSeconds - dur) > 0.5)
            Log.Write($"Preview duration differs: {Player.NaturalDuration.TimeSpan.TotalSeconds} / {dur}");
    }
    void Player_Ended(object s, RoutedEventArgs e) { Pause(); Seek(start); }
    void Player_Failed(object s, ExceptionRoutedEventArgs e)
    {
        Log.Write("Could not open the preview: " + e.ErrorException?.Message);
        StatusText.Text = Loc.T("review.previewFailed");
    }

    void Play()
    {
        if (pos >= end - 0.05 || pos < start) Seek(start);
        Player.Play(); playing = true; timer.Start();
        PlayBtn.Content = "\uE769"; PlayOverlay.Visibility = Visibility.Collapsed;
    }
    void Pause()
    {
        Player.Pause(); playing = false; timer.Stop();
        PlayBtn.Content = "\uE768"; PlayOverlay.Visibility = Visibility.Visible;
        pos = Player.Position.TotalSeconds; Layout();
    }
    void Toggle() { if (playing) Pause(); else Play(); }

    void Seek(double t)
    {
        pos = Math.Clamp(t, 0, dur);
        Player.Position = TimeSpan.FromSeconds(pos);
        Layout();
    }

    void OnTimer()
    {
        pos = Player.Position.TotalSeconds;
        if (playing && pos >= end) { Pause(); Seek(end); return; }
        Layout();
    }

    void Play_Click(object s, RoutedEventArgs e) => Toggle();
    void Preview_Click(object s, MouseButtonEventArgs e) => Toggle();

    // ---------- Trim bar ----------
    double W => Math.Max(1, TrimHost.ActualWidth);
    double X(double t) => t / dur * W;
    double T(double x) => Math.Clamp(x / W * dur, 0, dur);

    void Layout()
    {
        if (TrimHost.ActualWidth <= 0) return;
        double xs = X(start), xe = X(end), h = TrimHost.ActualHeight;
        Canvas.SetLeft(DimL, 0); DimL.Width = Math.Max(0, xs);
        Canvas.SetLeft(DimR, xe); DimR.Width = Math.Max(0, W - xe);
        Canvas.SetLeft(Sel, xs); Sel.Width = Math.Max(0, xe - xs);
        Canvas.SetLeft(HandleL, xs - HandleL.Width); Canvas.SetLeft(HandleR, xe);
        Canvas.SetLeft(Head, X(pos) - 1);
        InText.Text = "▸ " + Fmt(start);
        OutText.Text = Fmt(end) + " ◂";
        LenText.Text = Loc.F("review.selection", Fmt(end - start));
        PosText.Text = $"{Fmt(pos)} / {Fmt(dur)}";
    }

    void Trim_Size(object s, SizeChangedEventArgs e) => Layout();

    void Trim_Down(object s, MouseButtonEventArgs e)
    {
        double x = e.GetPosition(TrimHost).X;
        double xs = X(start), xe = X(end);
        if (x >= xs - 14 && x <= xs + 4) drag = Drag.In;
        else if (x >= xe - 4 && x <= xe + 14) drag = Drag.Out;
        else { drag = Drag.Head; if (playing) Pause(); Seek(T(x)); }
        TrimHost.CaptureMouse();
        e.Handled = true;
    }

    void Trim_Move(object s, MouseEventArgs e)
    {
        double x = e.GetPosition(TrimHost).X;
        if (drag == Drag.None)
        {
            double xs = X(start), xe = X(end);
            TrimHost.Cursor = (x >= xs - 14 && x <= xs + 4) || (x >= xe - 4 && x <= xe + 14) ? Cursors.SizeWE : Cursors.Hand;
            return;
        }
        double t = T(x);
        double minLen = Math.Min(0.2, dur / 4);
        if (drag == Drag.In) { start = Math.Min(t, end - minLen); if (playing) Pause(); Seek(start); }
        else if (drag == Drag.Out) { end = Math.Max(t, start + minLen); if (playing) Pause(); Seek(end); }
        else Seek(t);
    }

    void Trim_Up(object s, MouseButtonEventArgs e) { drag = Drag.None; TrimHost.ReleaseMouseCapture(); }

    void SetIn_Click(object s, RoutedEventArgs e) => SetIn();
    void SetOut_Click(object s, RoutedEventArgs e) => SetOut();
    void SetIn() { pos = Player.Position.TotalSeconds; start = Math.Min(pos, end - 0.1); Layout(); }
    void SetOut() { pos = Player.Position.TotalSeconds; end = Math.Max(pos, start + 0.1); Layout(); }
    void ResetTrim_Click(object s, RoutedEventArgs e) { start = 0; end = dur; Layout(); }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (NameBox.IsKeyboardFocused) { if (e.Key == Key.Enter) { Keyboard.ClearFocus(); e.Handled = true; } base.OnPreviewKeyDown(e); return; }
        switch (e.Key)
        {
            case Key.Space: Toggle(); e.Handled = true; break;
            case Key.I: SetIn(); e.Handled = true; break;
            case Key.O: SetOut(); e.Handled = true; break;
            case Key.Left: if (playing) Pause(); Seek(pos - (Keyboard.Modifiers == ModifierKeys.Shift ? 5 : 1)); e.Handled = true; break;
            case Key.Right: if (playing) Pause(); Seek(pos + (Keyboard.Modifiers == ModifierKeys.Shift ? 5 : 1)); e.Handled = true; break;
            case Key.Home: Seek(start); e.Handled = true; break;
            case Key.End: Seek(end); e.Handled = true; break;
        }
        base.OnPreviewKeyDown(e);
    }

    // ---------- Options ----------
    void Format_Changed(object s, SelectionChangedEventArgs e)
    {
        if (loading) return;
        UpdateOptionVisibility();
        if (FormatCombo.SelectedItem is FormatInfo f) { if (f.IsVideo) S.VideoFormat = f.Id; else S.AudioFormat = f.Id; S.Save(); }
    }

    void Opt_Changed(object s, SelectionChangedEventArgs e)
    {
        if (loading) return;
        S.Quality = TagOf(QualityCombo) ?? "high";
        S.Resolution = TagOf(ResCombo) ?? "orig";
        S.Save();
    }

    void UpdateOptionVisibility()
    {
        if (FormatCombo.SelectedItem is not FormatInfo f) return;
        ResPanel.Visibility = f.IsVideo ? Visibility.Visible : Visibility.Hidden;
        bool copyOk = f.Id is "mp4" or "mkv" or "mov";
        QCopy.Visibility = copyOk ? Visibility.Visible : Visibility.Collapsed;
        if (!copyOk && TagOf(QualityCombo) == "copy") Select(QualityCombo, "high");
        QualityCombo.IsEnabled = f.Id != "png"; // PNG is a lossless single frame
    }

    // ---------- Save ----------
    async Task<string> Export(string forceFormat = null)
    {
        if (exporting) return null;
        var f = forceFormat != null ? Exporter.Get(forceFormat) : FormatCombo.SelectedItem as FormatInfo;
        if (f == null) return null;
        if (playing) Pause();
        pos = Player.Position.TotalSeconds;
        var o = new ExportOptions { Format = f.Id, Quality = TagOf(QualityCombo) ?? "high", Resolution = TagOf(ResCombo) ?? "orig", Start = start, End = end, FramePos = pos, Encoder = (S.Encoder == "auto" ? S.DetectedEncoder : S.Encoder) == "nvenc" ? "nvenc" : "x264" };
        var name = string.IsNullOrWhiteSpace(NameBox.Text) ? take.DefaultName : NameBox.Text.Trim();
        if (f.Id == "png") name += Loc.F("file.frameSuffix", pos.ToString("0.0", Loc.Culture));
        string outPath = Exporter.UniquePath(S.OutputDir, name, f.Ext);
        exporting = true; cts = new CancellationTokenSource();
        SetUiBusy(true);
        try
        {
            var sw = Stopwatch.StartNew();
            string mode = Loc.T(o.Quality == "copy" && f.Id is "mp4" or "mkv" or "mov" ? "review.savingFast" : o.Encoder == "nvenc" ? "review.encodingGpu" : "review.encodingCpu");
            StatusText.Text = mode + "…";
            await Exporter.ExportAsync(take, o, outPath, p => Dispatcher.BeginInvoke(() =>
            {
                Progress.Value = p;
                double el = sw.Elapsed.TotalSeconds;
                string eta = p > 0.02 && el > 1 ? "  ·  " + Loc.F("review.eta", Math.Max(0, el / p - el)) : "";
                StatusText.Text = $"{mode}  {Loc.F("review.percent", p * 100)}{eta}";
            }), cts.Token);
            savedAny = true; lastSaved = outPath;
            var size = new FileInfo(outPath).Length;
            double secs = Math.Max(0.05, o.End - o.Start);
            StatusText.Text = "✓ " + Loc.F("review.saved", Path.GetFileName(outPath), size / 1048576.0, size * 8 / secs / 1e6, sw.Elapsed.TotalSeconds);
            Log.Write($"Saved {outPath} ({sw.Elapsed.TotalSeconds:0.0} s)");
            return outPath;
        }
        catch (OperationCanceledException) { StatusText.Text = Loc.T("review.cancelled"); return null; }
        catch (Exception ex) { StatusText.Text = Loc.T("review.saveFailed"); Dialog.Show(this, Loc.T("review.saveFailed"), ex.Message); return null; }
        finally { exporting = false; SetUiBusy(false); }
    }

    void SetUiBusy(bool b)
    {
        Progress.Value = 0;
        Progress.Visibility = b ? Visibility.Visible : Visibility.Collapsed;
        SaveBtn.IsEnabled = DiscardBtn.IsEnabled = FormatCombo.IsEnabled = !b;
        CutlineBtn.IsEnabled = !b && cutline != null;
    }

    async void Save_Click(object s, RoutedEventArgs e)
    {
        var path = await Export();
        bool hdrFile = take.Hdr && Path.GetExtension(path ?? "").ToLowerInvariant() is ".mp4" or ".mkv" or ".mov" or ".webm";
        if (path != null) _ = ShotToast.Recording(path, Math.Max(0.05, end - start), take.HasVideo, hdrFile ? take.SdrNits : null);
    }

    // ---------- Cutline ----------
    string cutline;

    /// <summary>The button is enabled if Cutline is installed; otherwise disabled with a tooltip saying why.</summary>
    void SetupCutlineButton()
    {
        cutline = CutlineLocator.Find();
        CutlineBtn.IsEnabled = cutline != null;
        CutlineBtn.ToolTip = Loc.T(cutline != null ? "review.openCutlineTip" : "review.cutlineMissing");
    }

    async void Cutline_Click(object s, RoutedEventArgs e)
    {
        if (cutline == null || !File.Exists(cutline)) { SetupCutlineButton(); return; }
        var f = FormatCombo.SelectedItem as FormatInfo;
        string file = lastSaved;
        // Always send an editable video (or audio) to the editor instead of GIF/PNG
        static bool Still(string p) => p != null && (p.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
        if (file == null || Still(file))
            file = await Export(f is { Id: "gif" or "png" } ? (take.HasVideo ? "mp4" : null) : null);
        if (file == null) return;
        try { Process.Start(new ProcessStartInfo(cutline, Ff.Q(file)) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(cutline) }); }
        catch (Exception ex) { Dialog.Show(this, Loc.T("review.cutlineFailed"), ex.Message); }
    }

    void Status_Click(object s, MouseButtonEventArgs e) { if (lastSaved != null) App.ShowInFolder(lastSaved); }
    void Folder_Click(object s, RoutedEventArgs e) => App.OpenFolder(S.OutputDir);

    void Discard_Click(object s, RoutedEventArgs e)
    {
        if (!savedAny && !Dialog.Show(this, Loc.T("review.discardTitle"), Loc.T("review.discardText"), Loc.T("common.delete"), Loc.T("common.cancel"))) return;
        savedAny = true; // confirmed
        Close();
    }

    void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Max_Click(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void Close_Click(object s, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (exporting)
        {
            if (!Dialog.Show(this, Loc.T("review.busyTitle"), Loc.T("review.busyText"), Loc.T("common.close"), Loc.T("review.wait"))) { e.Cancel = true; return; }
            cts?.Cancel();
        }
        else if (!savedAny && !NoConfirm && !Dialog.Show(this, Loc.T("review.unsavedTitle"), Loc.T("review.unsavedText"), Loc.T("review.deleteClose"), Loc.T("common.cancel")))
        {
            e.Cancel = true; return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        timer.Stop();
        frameCheck.Cancel();
        Player.Stop(); Player.Close(); Player.Source = null;
        Strip.Source = Wave.Source = BigWave.Source = null;
        var dir = take.Dir;
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                try { Directory.Delete(dir, true); return; } catch { await Task.Delay(500); }
            }
        });
        base.OnClosed(e);
    }
}
