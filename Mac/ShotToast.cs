using System.IO;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Path = System.IO.Path;

namespace Capture;

/// <summary>
/// Capture's own notification: a polaroid-style card with a thumbnail of the shot and a short camera flash, at the bottom right of
/// the display under the mouse. Never takes the focus, stacks, waits while the mouse is on it, hides by itself.
/// </summary>
public sealed class ShotToast : Window
{
    public enum Kind { Screenshot, Video, Audio, Info, Error, Update }

    static readonly List<ShotToast> open = new();
    public static IReadOnlyList<ShotToast> Open => open;
    readonly Kind kind;
    string file;                // saved file (null: screenshot only on the clipboard)
    readonly Bitmap image;      // screenshot (for copy / save)
    readonly Border card, flash;
    readonly Rectangle timeBar;
    readonly StackPanel actions = Ui.Row(6), caption;
    readonly TextBlock title, sub;
    readonly DispatcherTimer life = new() { Interval = TimeSpan.FromMilliseconds(50) };
    readonly double total; double used; bool hover;
    Action updateNow, skipVersion;
    public static bool NoAutoHide;   // tests: keep it open for the picture

    static readonly IBrush Paper = Overlay.Brush(0xFFFAF8F3), Ink = Overlay.Brush(0xFF22252B), Faint = Overlay.Brush(0xFF7D8089), Dark = Overlay.Brush(0xC0101216);

    ShotToast(Kind k, string titleText, string subText, Bitmap thumb, string badge, string path, Bitmap picture)
    {
        kind = k; file = path; image = picture;
        Overlay.Setup(this, Loc.T("toast.windowTitle"), activate: false);
        var body = new StackPanel { Width = 300 };

        if (thumb != null || k is Kind.Video or Kind.Audio or Kind.Screenshot)
        {
            var photo = new Panel { Height = 168, ClipToBounds = true, Children = { new Border { Background = Overlay.Brush(0xFF15171C), CornerRadius = new CornerRadius(2) } } };
            if (path != null) photo.Cursor = Overlay.Cursor(StandardCursorType.Hand);
            if (thumb != null) { var img = new Image { Source = thumb, Stretch = Stretch.Uniform }; RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality); photo.Children.Add(img); }
            else photo.Children.Add(AudioArt());
            Border Tag(Control c, HorizontalAlignment h, VerticalAlignment v) => new() { Background = Dark, CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 7, 2), Margin = new Thickness(8), HorizontalAlignment = h, VerticalAlignment = v, Child = c };
            TextBlock White(string t, double size, FontWeight w = default) { var x = Ui.Text(t, size, weight: w); x.Foreground = Brushes.White; return x; }
            if (!string.IsNullOrEmpty(badge)) { var t = White(badge, 11); t.FontFamily = Overlay.Mono; photo.Children.Add(Tag(t, HorizontalAlignment.Right, VerticalAlignment.Bottom)); }
            photo.Children.Add(Tag(k == Kind.Video ? Ui.Row(5, new Ellipse { Width = 7, Height = 7, Fill = Ui.Res("Rec"), VerticalAlignment = VerticalAlignment.Center }, White("REC", 10, FontWeight.SemiBold))
                : new GlyphIcon { Glyph = k == Kind.Audio ? "\uE8D6" : "\uE722", Size = 13, Brush = Brushes.White }, HorizontalAlignment.Left, VerticalAlignment.Top));
            flash = new Border { Background = Brushes.White, Opacity = 0.95, IsHitTestVisible = false, Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(550) }] };
            photo.Children.Add(flash);
            photo.PointerReleased += (_, _) => { if (file != null) OpenFile(); };
            body.Children.Add(photo);
        }

        // written on the polaroid
        title = new TextBlock { Text = titleText, FontFamily = new FontFamily("Noteworthy, Bradley Hand, Segoe Print, Segoe UI"), FontSize = 16, FontWeight = FontWeight.Bold, Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = k == Kind.Update ? 230 : 262, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        Control lead = k switch
        {
            Kind.Update => new Image { Source = App.Logo, Width = 30, Height = 30 },
            Kind.Error => Ui.Icon("\uE7BA", 16, "Rec"), Kind.Info => Ui.Icon("\uE946", 16, "Accent"), _ => null,
        };
        caption = Ui.Col(1, lead == null ? title : Ui.Row(9, lead, title)); caption.Margin = new Thickness(2, 10, 2, 0);
        sub = new TextBlock { Text = subText ?? "", FontSize = 11.5, Foreground = Faint, TextWrapping = TextWrapping.Wrap, MaxHeight = 80, TextTrimming = TextTrimming.CharacterEllipsis };
        if (k == Kind.Update)
        {
            sub.MaxHeight = double.PositiveInfinity; sub.Foreground = Ink; sub.FontSize = 12;
            caption.Children.Add(new TextBlock { Text = Loc.T("update.whatsNew"), FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Faint, Margin = new Thickness(0, 8, 0, 2) });
            caption.Children.Add(new ScrollViewer { Content = sub, MaxHeight = 110 });
        }
        else if (!string.IsNullOrEmpty(subText)) caption.Children.Add(sub);
        body.Children.Add(caption);
        actions.Margin = new Thickness(0, 10, 0, 2); body.Children.Add(actions);
        timeBar = new Rectangle { Height = 2, Width = 300, Fill = Ui.Res("Accent"), Opacity = 0.55, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, -4), RadiusX = 1, RadiusY = 1 };
        body.Children.Add(timeBar);

        var close = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = flash != null ? Dark : Brushes.Transparent, Cursor = Overlay.Cursor(StandardCursorType.Hand), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 6, 0), Child = new GlyphIcon { Glyph = "\uE711", Size = 10, Brush = flash != null ? Brushes.White : Faint, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        ToolTip.SetTip(close, Loc.T("common.close"));
        close.PointerReleased += (_, e) => { e.Handled = true; Close(); };
        card = new Border
        {
            Background = Paper, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 10, 10, 12), BorderBrush = Overlay.Brush(0x22000000), BorderThickness = new Thickness(1),
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 6, Blur = 24, Color = Color.FromUInt32(0x61000000) }), Margin = new Thickness(18, 14, 18, 22), Child = new Panel { Children = { body, close } },
            Opacity = 0, RenderTransform = new TranslateTransform(0, 26), RenderTransformOrigin = RelativePoint.Center,
            Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180) }],
        };
        ((TranslateTransform)card.RenderTransform).Transitions = [new DoubleTransition { Property = TranslateTransform.YProperty, Duration = TimeSpan.FromMilliseconds(360), Easing = new Avalonia.Animation.Easings.CubicEaseOut() }];
        Content = card;
        BuildActions();

        total = k switch { Kind.Update => 25, Kind.Error => 10, _ => 7 };
        life.Tick += (_, _) => { if (hover) return; used += 0.05; timeBar.Width = 300 * Math.Clamp(1 - used / total, 0, 1); if (used >= total) Close(); };
        PointerEntered += (_, _) => hover = true; PointerExited += (_, _) => hover = false;
        Opened += (_, _) =>
        {
            Measure_(); PlaceAll();   // now with the real styles
            card.Opacity = 1; ((TranslateTransform)card.RenderTransform).Y = 0; if (flash != null) flash.Opacity = 0;
            if (!NoAutoHide) life.Start();
        };
        Closed += (_, _) => { life.Stop(); open.Remove(this); PlaceAll(); };
    }

    static Control AudioArt()
    {
        var row = Ui.Row(4); row.HorizontalAlignment = HorizontalAlignment.Center;
        var rnd = new Random(7);
        for (int i = 0; i < 28; i++) row.Children.Add(new Rectangle { Width = 4, Height = 10 + 60 * Math.Abs(Math.Sin(i * 0.55)) * (0.5 + rnd.NextDouble() * 0.5), RadiusX = 2, RadiusY = 2, Fill = Overlay.Brush(0xFF9A7BFF), VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    void BuildActions()
    {
        actions.Children.Clear();
        void Btn(string text, string icon, bool primary, Action a, string tip = null) { var b = Ui.Button(icon, text, a, primary ? "paperaccent" : "paper", tip); if (text == null) { b.Width = 32; b.Padding = default; } actions.Children.Add(b); }
        actions.IsVisible = kind is not (Kind.Info or Kind.Error);
        if (kind == Kind.Update)
        {
            Btn(Loc.T("update.update"), "\uE896", true, () => { Close(); updateNow?.Invoke(); });
            Btn(Loc.T("update.later"), null, false, Close);
            Btn(Loc.T("update.skip"), null, false, () => { skipVersion?.Invoke(); Close(); });
        }
        else if (file != null)
        {
            Btn(Loc.T("toast.open"), "\uE8E5", true, OpenFile);
            Btn(Loc.T("toast.copy"), "\uE8C8", false, CopyIt);
            Btn(null, "\uED25", false, () => { Files.Reveal(file); Close(); }, Loc.T("toast.showFolder"));
            if (kind is Kind.Video or Kind.Audio && Files.Cutline() is { } cut) Btn(null, "\uE8C6", false, () => { Files.OpenInCutline(cut, file); Close(); }, Loc.T("toast.cutline"));
        }
        else if (image != null)
        {
            // only on the clipboard: offer to keep it as a file too
            Btn(Loc.T("toast.save"), "\uE74E", true, SaveShot);
            Btn(Loc.T("toast.copy"), "\uE8C8", false, CopyIt);
        }
    }

    void OpenFile() { if (file == null || !File.Exists(file)) return; Files.Open(file); Close(); }

    async void CopyIt()
    {
        bool ok = false;
        try
        {
            if (image != null) ok = await Files.CopyPicture(image, Clipboard);
            else if (await StorageProvider.TryGetFileFromPathAsync(file) is { } f) { await Clipboard.SetFileAsync(f); ok = true; }
        }
        catch (Exception e) { Log.Write("Clipboard: " + e.Message); }
        title.Text = Loc.T(ok ? "toast.copied" : "annot.copyFailed"); used = 0;
    }

    void SaveShot()
    {
        try
        {
            var path = Exporter.UniquePath(App.Me?.S?.OutputDir ?? Settings.DefaultOutputDir, Loc.F("file.screenshot", DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss")), ".png");
            image.Save(path, new PngBitmapEncoderOptions());
            file = path; title.Text = Loc.T("toast.shotSaved"); sub.Text = Path.GetFileName(path);
            if (sub.Parent == null) caption.Children.Add(sub);
            BuildActions(); Measure_(); PlaceAll();
        }
        catch (Exception e) { Log.Write("Save: " + e.Message); title.Text = Loc.T("review.saveFailed"); }
        used = 0;
    }

    void Measure_() { card.InvalidateMeasure(); card.Measure(Size.Infinity); Width = Math.Ceiling(card.DesiredSize.Width); Height = Math.Ceiling(card.DesiredSize.Height); }

    /// <summary>Stacks all notifications at the bottom right of the display under the mouse, above the Dock.</summary>
    static void PlaceAll()
    {
        if (open.Count == 0) return;
        var d = MacNative.DisplayUnderMouse();
        double right = d.Bounds.Right, bottom = d.Bounds.Bottom;
        try
        {
            // points on a Mac; the working area leaves out the Dock
            var s = open[0].Screens.All.FirstOrDefault(x => Math.Abs(x.Bounds.X - d.Bounds.X) < 2 && Math.Abs(x.Bounds.Y - d.Bounds.Y) < 2);
            if (s != null && OperatingSystem.IsMacOS()) { right = s.WorkingArea.Right; bottom = s.WorkingArea.Bottom; }
        }
        catch { }
        // the window has a transparent margin for the shadow (18 left/right, 14 top, 22 bottom)
        double y = bottom + 14;
        foreach (var t in open) { y -= t.Height; t.Position = new PixelPoint((int)(right - t.Width + 10), (int)y); y += 28; }
    }

    /// <summary>Close every notification at once (before a screenshot or recording).</summary>
    public static void CloseAll() { foreach (var t in open.ToList()) t.Close(); }

    static ShotToast Present(ShotToast t) { open.Insert(0, t); t.Measure_(); PlaceAll(); MacNative.Show(t, MacNative.LevelStatus, shadow: false); return t; }
    static bool Allowed => App.Me?.S?.Notifications != false;

    // ---------- entry points ----------

    /// <summary>After a screenshot: path null = only copied to the clipboard.</summary>
    public static ShotToast Screenshot(Bitmap bmp, string path, bool copied)
    {
        if (!Allowed) return null;
        var px = bmp.PixelSize;
        string t = path == null ? Loc.T(copied ? "toast.shotCopied" : "annot.copyFailed") : Loc.T("toast.shotSaved");
        string s = (path != null ? Path.GetFileName(path) + "  ·  " : "") + $"{px.Width} × {px.Height}" + (path != null && copied ? "\n" + Loc.T("annot.alsoCopied") : "");
        var thumb = bmp;
        if (px.Width > 640)
        {
            // drawn smaller: Bitmap.CreateScaledBitmap refuses rendered pictures
            var small = new RenderTargetBitmap(new PixelSize(640, Math.Max(1, (int)(640.0 * px.Height / px.Width))));
            using (var dc = small.CreateDrawingContext()) using (dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.MediumQuality })) dc.DrawImage(bmp, new Rect(small.Size));
            thumb = small;
        }
        return Present(new ShotToast(Kind.Screenshot, t, s, thumb, null, path, bmp));
    }

    /// <summary>After a recording was saved: a frame from the file as the photo.</summary>
    public static async Task<ShotToast> Recording(string path, double seconds, bool hasVideo)
    {
        if (!Allowed || !File.Exists(path)) return null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        bool video = hasVideo && ext is not (".mp3" or ".m4a" or ".wav" or ".flac" or ".ogg" or ".opus");
        Bitmap thumb = null;
        try
        {
            if (ext == ".png") { using var s = File.OpenRead(path); thumb = Bitmap.DecodeToWidth(s, 640); }
            else if (video)
            {
                var jpg = Path.Combine(AppPaths.Cache, Guid.NewGuid().ToString("N") + ".jpg"); Directory.CreateDirectory(AppPaths.Cache);
                await Ff.RunAsync($"-y -ss {Ff.F(Math.Max(0, seconds / 3))} -i {Ff.Q(path)} -frames:v 1 -vf \"scale=640:-2\" -q:v 4 {Ff.Q(jpg)}");
                if (File.Exists(jpg)) { thumb = new Bitmap(jpg); File.Delete(jpg); }
            }
        }
        catch (Exception e) { Log.Write("Notification picture: " + e.Message); }
        var len = TimeSpan.FromSeconds(Math.Max(0, seconds));
        var kind = ext == ".png" ? Kind.Screenshot : video ? Kind.Video : Kind.Audio;
        string sub = Path.GetFileName(path) + "  ·  " + Loc.F("toast.size", new FileInfo(path).Length / 1048576.0);
        return Present(new ShotToast(kind, Loc.T(kind == Kind.Audio ? "toast.audioSaved" : "toast.recSaved"), sub, thumb, ext == ".png" ? null : len.ToString(len.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss"), path, null));
    }

    public static ShotToast Update(string version, string notes, Action update, Action skip) =>
        Present(new ShotToast(Kind.Update, Loc.F("update.ready", "Capture", version), string.IsNullOrWhiteSpace(notes) ? Loc.T("update.noNotes") : notes.Trim(), null, null, null, null) { updateNow = update, skipVersion = skip });

    /// <summary>A plain message; failures are shown even when notifications are off.</summary>
    public static ShotToast Message(string titleText, string text, bool error) => !Allowed && !error ? null : Present(new ShotToast(error ? Kind.Error : Kind.Info, titleText, text, null, null, null, null));
}
