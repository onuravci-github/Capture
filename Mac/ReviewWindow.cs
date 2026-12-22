using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Path = System.IO.Path;

namespace Capture;

/// <summary>After a recording: play, trim start/end, choose a format, save.</summary>
public sealed class ReviewWindow : Window
{
    readonly Take take;
    static Settings S => App.Me.S;
    readonly double dur; double start, end, pos;
    bool loading = true, exporting, savedAny, closeNow;
    string lastSaved;
    enum Drag { None, In, Out, Head }
    Drag drag;
    readonly DispatcherTimer timer;
    CancellationTokenSource cts;

    readonly Player player;
    readonly Button playBtn, saveBtn, discardBtn, cutlineBtn, folderBtn, revealBtn;
    readonly Border playOverlay;
    readonly TextBlock posText = Mono(13, "Text"), inText = Mono(12, "Io"), outText = Mono(12, "Io"), lenText = Ui.Text("", 12, "TextDim"), status = Ui.Text("", 12, "TextDim");
    readonly TrimBar trim;
    readonly TextBox nameBox;
    readonly ComboBox format, quality, resolution;
    readonly StackPanel resPanel;
    readonly ProgressBar progress = new() { Maximum = 1, Height = 4, MinHeight = 4, IsVisible = false, VerticalAlignment = VerticalAlignment.Bottom };
    readonly Image bigWave = new() { Stretch = Stretch.Fill, Margin = new Thickness(24, 40), Opacity = 0.95 };
    readonly string cutline = Files.Cutline();

    readonly Control SlowNote;

    static TextBlock Mono(double size, string color) { var t = Ui.Text("", size, color); t.FontFamily = Overlay.Mono; return t; }

    /// <param name="kept">Pictures a second the Mac managed, if it was too slow for the chosen rate; otherwise 0.</param>
    public ReviewWindow(Take t, int kept = 0)
    {
        take = t; dur = Math.Max(0.1, t.Duration); end = dur;
        Title = Loc.T("review.windowTitle"); Width = 900; Height = 640; MinWidth = 700; MinHeight = 500; WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var info = Ui.Text((t.HasVideo ? $"{t.Width}×{t.Height}  ·  " : Loc.T("review.audio") + "  ·  ") + Fmt(dur) + (t.HasVideo && !t.HasAudio ? "  ·  " + Loc.T("review.silent") : ""), 12, "TextDim");
        var title = TitleBar.Brand(Loc.T("review.title"), info);
        var top = new Panel { Background = Brushes.Transparent, Children = { title } };
        title.HorizontalAlignment = HorizontalAlignment.Left; TitleBar.Attach(this, title);
        top.PointerPressed += (_, e) => { if (!e.GetCurrentPoint(top).Properties.IsLeftButtonPressed) return; if (e.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; else BeginMoveDrag(e); };

        // preview
        player = new Player(t);
        playOverlay = new Border { Width = 64, Height = 64, CornerRadius = new CornerRadius(32), Background = Overlay.Brush(0x99000000), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Child = Ui.Icon("\uE768", 26, "Text") };
        playOverlay.Child.Margin = new Thickness(4, 0, 0, 0);
        var view = new Panel { Children = { player }, Background = Brushes.Black };
        if (!t.HasVideo)
        {
            player.IsVisible = false; view.Background = Ui.Res("Bg1"); view.Children.Add(bigWave);
            var note = Ui.Icon("\uE8D6", 20, "TextFaint"); note.HorizontalAlignment = HorizontalAlignment.Left; note.VerticalAlignment = VerticalAlignment.Top; note.Margin = new Thickness(16); view.Children.Add(note);
        }
        view.Children.Add(playOverlay);
        view.PointerPressed += (_, e) => { if (e.GetCurrentPoint(view).Properties.IsLeftButtonPressed) Toggle(); };
        var preview = new Border { Margin = new Thickness(16, 4, 16, 0), CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = view };

        // playback and trimming
        playBtn = Ui.Button("\uE768", null, Toggle, "icon", Loc.T("review.playTip"));
        var trimBtns = Ui.Row(4, Ui.Button(null, Loc.T("review.setIn"), SetIn, "ghost", Loc.T("review.setInTip")), Ui.Button(null, Loc.T("review.setOut"), SetOut, "ghost", Loc.T("review.setOutTip")),
            Ui.Button(null, Loc.T("review.reset"), () => { start = 0; end = dur; Layout_(); }, "ghost", Loc.T("review.resetTip")));
        trim = new TrimBar(this) { Height = 68 };
        inText.HorizontalAlignment = HorizontalAlignment.Left; outText.HorizontalAlignment = HorizontalAlignment.Right; lenText.HorizontalAlignment = HorizontalAlignment.Center;
        var play = Ui.Col(0, Ui.Grid("Auto,Auto,*,Auto", "Auto", (playBtn, 0, 0), (posText, 1, 0), (trimBtns, 3, 0)), trim, new Panel { Margin = new Thickness(0, 3, 0, 0), Children = { inText, lenText, outText } });
        posText.Margin = new Thickness(6, 0, 0, 0); play.Margin = new Thickness(16, 10, 16, 0);

        if (kept > 0)
        {
            var note = Ui.Grid("Auto,*", "Auto", (Ui.Icon("\uE946", 14, "Io"), 0, 0), (Ui.Text(Loc.F("mac.slow.review", kept, Math.Round(t.Fps)) + " " + Loc.T(t.Fps > 30 ? "mac.slow.tip60" : "mac.slow.tip"), 12, "TextDim", margin: new Thickness(8, 0, 0, 0), wrap: true), 1, 0));
            note.Margin = new Thickness(0, 8, 0, 0); play.Children.Add(note); SlowNote = note;
        }

        // options
        nameBox = new TextBox { Text = t.DefaultName };
        var fmts = Exporter.Formats.Where(f => t.HasVideo || !f.IsVideo).Where(f => t.HasAudio || f.IsVideo).ToList();
        format = new ComboBox { ItemsSource = fmts, SelectedItem = fmts.FirstOrDefault(f => f.Id == (t.HasVideo ? S.VideoFormat : S.AudioFormat)) ?? fmts[0] };
        quality = Combo([("copy", "review.qCopy", "review.qCopyTip"), ("high", "review.qHigh", "review.qHighTip"), ("medium", "review.qMedium", null), ("low", "review.qLow", null)], S.Quality);
        resolution = Combo([("orig", "review.resOrig", null), ("1080", "1080p", null), ("720", "720p", null), ("480", "480p", null)], S.Resolution);
        static StackPanel Field(string label, Control c) => Ui.Col(5, Ui.Text(Loc.T(label), 12, "TextDim"), c);
        resPanel = Field("review.resolution", resolution);
        var opts = Ui.Grid("2*,1.3*,1.3*,1*", "Auto", (Field("review.fileName", nameBox), 0, 0), (Field("review.format", format), 1, 0), (Field("review.quality", quality), 2, 0), (resPanel, 3, 0)); opts.ColumnSpacing = 12;
        var card = Ui.Card(opts, new Thickness(14)); card.Margin = new Thickness(16, 12, 16, 0);
        format.SelectionChanged += (_, _) => { if (loading) return; UpdateOptions(); if (Format is { } f) { if (f.IsVideo) S.VideoFormat = f.Id; else S.AudioFormat = f.Id; S.Save(); } };
        foreach (var c in new[] { quality, resolution }) c.SelectionChanged += (_, _) => { if (loading) return; S.Quality = TagOf(quality) ?? "high"; S.Resolution = TagOf(resolution) ?? "orig"; S.Save(); };
        loading = false;
        UpdateOptions();

        // bottom bar
        discardBtn = Ui.Button("\uE74D", Loc.T("common.delete"), Discard, "ghost", Loc.T("review.discardTip"));
        // before saving it leads to the folder, afterwards to the file
        status.Text = Loc.F("review.folder", Ui.Home(S.OutputDir)); ToolTip.SetTip(status, S.OutputDir); status.Cursor = Overlay.Cursor(StandardCursorType.Hand);
        status.PointerPressed += (_, _) => { if (lastSaved != null) Files.Reveal(lastSaved); else if (!exporting) Files.OpenFolder(S.OutputDir); };
        folderBtn = Ui.Button("\uED25", null, () => Files.OpenFolder(S.OutputDir), "icon", Loc.T("common.openFolder"));
        revealBtn = Ui.Button(null, Loc.T("toast.showFolder"), () => Files.Reveal(lastSaved)); revealBtn.IsVisible = false;
        cutlineBtn = Ui.Button("\uE8C6", Loc.T("review.openCutline"), OpenCutline, tip: Loc.T("review.openCutlineTip")); cutlineBtn.IsVisible = cutline != null;
        saveBtn = Ui.Button("\uE74E", Loc.T("common.save"), Save, "accent"); saveBtn.MinWidth = 110;
        var foot = Ui.Grid("Auto,*,Auto", "36", (discardBtn, 0, 0), (new Panel { Margin = new Thickness(14, 0), Children = { status, progress } }, 1, 0),
            (Ui.Row(8, folderBtn, revealBtn, cutlineBtn, saveBtn), 2, 0));
        foot.Margin = new Thickness(16, 12, 16, 14);
        Content = Ui.Grid("*", "52,*,Auto,Auto,Auto", (top, 0, 0), (preview, 0, 1), (play, 0, 2), (card, 0, 3), (foot, 0, 4));

        timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
        timer.Tick += (_, _) => { pos = player.Position; if (player.Playing && pos >= end - 0.01) { Pause(); Seek(end); return; } Layout_(); };
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        Opened += (_, _) => { Seek(0); _ = Pictures(); };
        Closing += OnClosing_;
        Closed += (_, _) => Cleanup();
    }

    static ComboBox Combo((string tag, string text, string tip)[] items, string chosen)
    {
        var c = new ComboBox();
        foreach (var (tag, text, tip) in items) { var i = new ComboBoxItem { Tag = tag, Content = text.Contains('.') ? Loc.T(text) : text }; if (tip != null) ToolTip.SetTip(i, Loc.T(tip)); c.Items.Add(i); }
        Select(c, chosen); return c;
    }
    static void Select(ComboBox c, string tag) => c.SelectedItem = c.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? c.Items[0];
    static string TagOf(ComboBox c) => (c.SelectedItem as ComboBoxItem)?.Tag as string;
    FormatInfo Format => format.SelectedItem as FormatInfo;

    static string Fmt(double s) { var t = TimeSpan.FromSeconds(Math.Max(0, s)); return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.f") : t.ToString(@"mm\:ss\.f"); }

    /// <summary>Filmstrip and waveform for the trim bar.</summary>
    async Task Pictures()
    {
        static Bitmap Load(string p) { using var s = File.OpenRead(p); return new Bitmap(s); }
        try
        {
            if (take.HasVideo)
            {
                var strip = Path.Combine(take.Dir, "strip.jpg"); const int n = 14;
                await Ff.RunAsync($"-y -i {Ff.Q(take.Video)} -vf \"fps={Ff.F(n / dur)},scale=-2:72,tile={n}x1\" -frames:v 1 -q:v 4 {Ff.Q(strip)}");
                if (File.Exists(strip)) trim.Strip = Load(strip);
            }
            if (take.HasAudio)
            {
                var wave = Path.Combine(take.Dir, "wave.png");
                await Ff.RunAsync($"-y -i {Ff.Q(take.Audio)} -filter_complex \"aformat=channel_layouts=mono,compand=gain=4,showwavespic=s=1400x{(take.HasVideo ? 40 : 160)}:colors={(take.HasVideo ? "0xFFFFFFB0" : "0x9A7BFF")}\" -frames:v 1 {Ff.Q(wave)}");
                if (File.Exists(wave)) { trim.Wave = Load(wave); trim.WaveOnly = !take.HasVideo; if (!take.HasVideo) bigWave.Source = trim.Wave; }
            }
            trim.InvalidateVisual();
        }
        catch (Exception ex) { Log.Write("Filmstrip: " + ex.Message); }
    }

    // ---------- playback ----------

    void Play()
    {
        if (pos >= end - 0.05 || pos < start) pos = start;
        player.Play(pos); timer.Start();
        ((GlyphIcon)playBtn.Content).Glyph = "\uE769"; playOverlay.IsVisible = false;
    }
    void Pause()
    {
        if (!player.Playing) return;
        player.Pause(); timer.Stop();
        ((GlyphIcon)playBtn.Content).Glyph = "\uE768"; playOverlay.IsVisible = true;
        pos = player.Position; Layout_();
    }
    void Toggle() { if (player.Playing) Pause(); else Play(); }
    void Seek(double t) { Pause(); pos = Math.Clamp(t, 0, dur); player.Seek(pos); Layout_(); }

    void Layout_()
    {
        inText.Text = "▸ " + Fmt(start); outText.Text = Fmt(end) + " ◂"; lenText.Text = Loc.F("review.selection", Fmt(end - start)); posText.Text = $"{Fmt(pos)} / {Fmt(dur)}";
        trim.InvalidateVisual();
    }

    void SetIn() { start = Math.Min(pos, end - Math.Min(0.1, dur / 4)); Layout_(); }
    void SetOut() { end = Math.Max(pos, start + Math.Min(0.1, dur / 4)); Layout_(); }

    /// <summary>Filmstrip with the two trim handles and the playhead.</summary>
    sealed class TrimBar : Control
    {
        const double Pad = 14;   // room for the handles at both ends
        readonly ReviewWindow w;
        public Bitmap Strip, Wave; public bool WaveOnly;
        double Inner => Math.Max(1, Bounds.Width - 2 * Pad);
        double X(double t) => Pad + t / w.dur * Inner;
        double T(double x) => Math.Clamp((x - Pad) / Inner * w.dur, 0, w.dur);

        public TrimBar(ReviewWindow owner)
        {
            w = owner;
            PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                double x = e.GetPosition(this).X;
                w.drag = Grip(x);
                if (w.drag == Drag.Head) w.Seek(T(x));
                e.Pointer.Capture(this);
            };
            PointerMoved += (_, e) =>
            {
                double x = e.GetPosition(this).X;
                if (w.drag == Drag.None) { Cursor = Overlay.Cursor(Grip(x) == Drag.Head ? StandardCursorType.Arrow : StandardCursorType.SizeWestEast); return; }
                double t = T(x), least = Math.Min(0.2, w.dur / 4);
                if (w.drag == Drag.In) w.Seek(w.start = Math.Clamp(t, 0, w.end - least));
                else if (w.drag == Drag.Out) w.Seek(w.end = Math.Clamp(t, w.start + least, w.dur));
                else w.Seek(t);
            };
            PointerReleased += (_, e) => { w.drag = Drag.None; e.Pointer.Capture(null); };
        }

        Drag Grip(double x) { double a = X(w.start), b = X(w.end); return x >= a - 14 && x <= a + 4 ? Drag.In : x >= b - 4 && x <= b + 14 ? Drag.Out : Drag.Head; }

        public override void Render(DrawingContext dc)
        {
            dc.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
            var r = new Rect(Pad, 5, Inner, 58);
            using (dc.PushClip(new RoundedRect(r, 8)))
            {
                dc.FillRectangle(Ui.Res("Bg2"), r);
                if (Strip != null) using (dc.PushOpacity(0.9)) dc.DrawImage(Strip, r);
                if (Wave != null) using (dc.PushOpacity(WaveOnly ? 0.85 : 0.6)) dc.DrawImage(Wave, WaveOnly ? r : new Rect(r.X, r.Bottom - 26, r.Width, 26));
            }
            double a = X(w.start), b = X(w.end); IBrush dim = Overlay.Brush(0xC80D0E11), io = Ui.Res("Io"), mark = Overlay.Brush(0x80000000);
            dc.FillRectangle(dim, new Rect(r.X, r.Y, Math.Max(0, a - r.X), r.Height)); dc.FillRectangle(dim, new Rect(b, r.Y, Math.Max(0, r.Right - b), r.Height));
            dc.FillRectangle(io, new Rect(a, r.Y, b - a, 2)); dc.FillRectangle(io, new Rect(a, r.Bottom - 2, b - a, 2));
            dc.DrawRectangle(io, null, new RoundedRect(new Rect(a - 12, r.Y, 12, r.Height), 6, 0, 0, 6)); dc.DrawRectangle(io, null, new RoundedRect(new Rect(b, r.Y, 12, r.Height), 0, 6, 6, 0));
            foreach (double x in new[] { a - 7, b + 5 }) dc.DrawRectangle(mark, null, new Rect(x, r.Center.Y - 9, 2, 18), 1, 1);
            dc.DrawRectangle(Brushes.White, null, new Rect(X(w.pos) - 1, 0, 2, 68), 1, 1);
        }
    }

    void OnKey(object s, KeyEventArgs e)
    {
        if (TitleBar.ListOpen(this)) return;   // the open list takes Esc and the arrow keys
        bool cmd = Ui.Cmd(e.KeyModifiers), typing = nameBox.IsKeyboardFocusWithin;
        if (cmd && e.Key == Key.W) { Close(); e.Handled = true; return; }
        if (cmd && e.Key == Key.M) { WindowState = WindowState.Minimized; e.Handled = true; return; }
        if (cmd && e.Key == Key.S) { Save(); e.Handled = true; return; }
        if (typing) { if (e.Key is Key.Enter or Key.Escape) { Focus(); e.Handled = true; } return; }
        if (cmd) return;
        double step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 5 : 1;
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Space: Toggle(); break;
            case Key.I: SetIn(); break;
            case Key.O: SetOut(); break;
            case Key.Left: Seek(pos - step); break;
            case Key.Right: Seek(pos + step); break;
            case Key.Home: Seek(start); break;
            case Key.End: Seek(end); break;
            default: e.Handled = false; break;
        }
    }

    // ---------- save ----------

    void UpdateOptions()
    {
        if (Format is not { } f) return;
        resPanel.Opacity = f.IsVideo ? 1 : 0; resPanel.IsHitTestVisible = f.IsVideo;
        bool copyOk = f.Id is "mp4" or "mkv" or "mov";
        quality.Items.OfType<ComboBoxItem>().First().IsVisible = copyOk;
        if (!copyOk && TagOf(quality) == "copy") { bool l = loading; loading = true; Select(quality, "high"); loading = l; }
        quality.IsEnabled = f.Id != "png";   // PNG is a lossless single frame
    }

    Task running = Task.CompletedTask;   // the export, until it has cleaned up

    async Task<string> Export(string force = null)
    {
        if (exporting) return null;
        var f = force != null ? Exporter.Get(force) : Format;
        if (f == null) return null;
        Pause();
        var o = new ExportOptions { Format = f.Id, Quality = TagOf(quality) ?? "high", Resolution = TagOf(resolution) ?? "orig", Start = start, End = end, FramePos = pos, Encoder = (S.Encoder == "auto" ? S.DetectedEncoder : S.Encoder) == "vt" ? "vt" : "x264" };
        var name = string.IsNullOrWhiteSpace(nameBox.Text) ? take.DefaultName : nameBox.Text.Trim();
        if (f.Id == "png") name += Loc.F("file.frameSuffix", pos.ToString("0.0", Loc.Culture));
        exporting = true; cts = new CancellationTokenSource(); UiBusy(true); ToolTip.SetTip(status, null);
        var done = new TaskCompletionSource(); running = done.Task;
        string path = null; bool whole = false;
        void Drop() { if (path != null && !whole) try { File.Delete(path); } catch { } }   // half a file is no recording
        try
        {
            path = Exporter.UniquePath(S.OutputDir, name, f.Ext);
            var sw = Stopwatch.StartNew();
            string mode = Loc.T(o.Quality == "copy" && f.Id is "mp4" or "mkv" or "mov" ? "review.savingFast" : o.Encoder == "vt" ? "review.encodingGpu" : "review.encodingCpu");
            status.Text = mode + "…";
            await Exporter.ExportAsync(take, o, path, p => Dispatcher.UIThread.Post(() =>
            {
                if (!exporting) return;
                progress.Value = p; double el = sw.Elapsed.TotalSeconds;
                status.Text = $"{mode}  {Loc.F("review.percent", p * 100)}{(p > 0.02 && el > 1 ? "  ·  " + Loc.F("review.eta", Math.Max(0, el / p - el)) : "")}";
            }), cts.Token);
            whole = true;
            // one frame isn't the recording: closing still asks
            if (f.Id != "png") savedAny = true;
            lastSaved = path; revealBtn.IsVisible = true; folderBtn.IsVisible = false;
            long size = new FileInfo(path).Length; double secs = Math.Max(0.05, o.End - o.Start);
            status.Text = "✓ " + Loc.F("review.saved", Path.GetFileName(path), size / 1048576.0);
            ToolTip.SetTip(status, Loc.F("mac.review.savedMore", Ui.Home(path), size * 8 / secs / 1e6, sw.Elapsed.TotalSeconds));
            App.Me.ReviewsChanged();
            Log.Write($"Saved {path} ({sw.Elapsed.TotalSeconds:0.0} s)");
            return path;
        }
        catch (OperationCanceledException) { status.Text = Loc.T("review.cancelled"); Drop(); return null; }
        catch (Exception ex) { Log.Write("Export: " + ex.Message); Drop(); status.Text = Loc.T("review.saveFailed"); await Dialog.Show(this, Loc.T("review.saveFailed"), ex.Message); return null; }
        finally { exporting = false; UiBusy(false); done.TrySetResult(); }
    }

    void UiBusy(bool b) { progress.Value = 0; progress.IsVisible = b; saveBtn.IsEnabled = discardBtn.IsEnabled = format.IsEnabled = cutlineBtn.IsEnabled = !b; }

    async void Save() => await SaveNow();

    async Task<string> SaveNow(string force = null)
    {
        var path = await Export(force);
        if (path != null) _ = ShotToast.Recording(path, Math.Max(0.05, end - start), take.HasVideo);
        return path;
    }

    async void OpenCutline()
    {
        static bool Still(string p) => p != null && Path.GetExtension(p).ToLowerInvariant() is ".gif" or ".png";
        var file = lastSaved;
        // always send an editable video (or audio), not a GIF/PNG
        if (file == null || Still(file)) file = await Export(Format is { Id: "gif" or "png" } ? "mp4" : null);
        if (file != null) Files.OpenInCutline(cutline, file);
    }

    async void Discard()
    {
        if (!savedAny && !await Dialog.Show(this, Loc.T("review.discardTitle"), Loc.T("review.discardText"), Loc.T("common.delete"), Loc.T("common.cancel"), danger: true)) return;
        closeNow = true; Close();
    }

    // ---------- close ----------

    async void OnClosing_(object s, WindowClosingEventArgs e)
    {
        if (closeNow || savedAny && !exporting) return;
        e.Cancel = true;
        await TryClose();
    }

    /// <summary>Closing it loses nothing.</summary>
    public bool Saved => savedAny && !exporting;

    bool asking;
    /// <summary>
    /// Asks if something would be lost; true if the window is closed now. A recording that isn't saved is only given up by "Don't Save"
    /// (or Delete): a cancelled or failed export leaves the window open.
    /// </summary>
    public async Task<bool> TryClose()
    {
        if (asking) return false;
        asking = true;
        try
        {
            if (exporting)
            {
                if (!await Dialog.Show(this, Loc.T("review.busyTitle"), Loc.T("review.busyText"), Loc.T("mac.review.stopSaving"), Loc.T("review.wait"), danger: true)) return false;
                cts?.Cancel();
                await running;   // it may also have finished in the meantime
            }
            if (!savedAny)
                switch (await Dialog.Choose(this, Loc.T("review.unsavedTitle"), Loc.T("review.unsavedText"), Loc.T("common.save"), Loc.T("common.cancel"), Loc.T("mac.review.dontSave")))
                {
                    case Answer.No: return false;
                    // "this frame" as PNG would not save the recording
                    case Answer.Yes: if (await SaveNow(Format is { Id: "png" } ? "mp4" : null) == null || !savedAny) return false; break;
                }
            closeNow = true; Close(); return true;
        }
        finally { asking = false; }
    }

    void Cleanup()
    {
        timer.Stop(); player.Dispose();
        var dir = take.Dir;
        _ = Task.Run(async () => { for (int i = 0; i < 10; i++) { try { Directory.Delete(dir, true); return; } catch { await Task.Delay(500); } } });
    }

#if LOCAL_TESTS
    internal bool SlowNoteShown => SlowNote is { IsVisible: true };
    internal Player View => player;
    internal string TakeFolder => take.Dir;
    internal (double start, double end, double pos) Range => (start, end, pos);
    internal void TestTrim(double a, double b) { start = a; end = b; Seek(a); }
    internal Task<string> TestExport(string fmt, string q) { format.SelectedItem = ((List<FormatInfo>)format.ItemsSource).First(f => f.Id == fmt); Select(quality, q); return Export(); }
    internal void TestToggle() => Toggle();
    internal void TestSeek(double t) => Seek(t);
    internal string StatusText => status.Text;
    internal bool Exporting => exporting;
    internal bool RevealShown => revealBtn.IsVisible && !folderBtn.IsVisible;
#endif
}
