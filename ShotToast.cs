using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Capture;

/// <summary>When Capture may pop up a notification: the setting, Do Not Disturb / Focus Assist and fullscreen apps.</summary>
static class NotifyPolicy
{
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("ntdll.dll")] static extern int NtQueryWnfStateData(ref ulong stateName, IntPtr typeId, IntPtr explicitScope, out uint changeStamp, out int buffer, ref uint bufferSize);
    const ulong WNF_SHEL_QUIETHOURS_ACTIVE_PROFILE_CHANGED = 0xd83063ea3bf1c75;

#if LOCAL_TESTS
    /// <summary>Tests only: pretend the system is quiet / not quiet.</summary>
    internal static bool? TestQuiet;
#else
    static readonly bool? TestQuiet = null;
#endif

    /// <summary>Focus Assist level: 0 off, 1 priority only, 2 alarms only (-1 unknown).</summary>
    public static int FocusAssist()
    {
        try
        {
            ulong name = WNF_SHEL_QUIETHOURS_ACTIVE_PROFILE_CHANGED;
            uint size = 4;
            return NtQueryWnfStateData(ref name, IntPtr.Zero, IntPtr.Zero, out _, out int v, ref size) == 0 ? v : -1;
        }
        catch { return -1; }
    }

    /// <summary>True while a fullscreen app, game or presentation runs, or Do Not Disturb / Focus Assist is on.</summary>
    public static bool Quiet()
    {
        if (TestQuiet is { } t) return t;
        try
        {
            // 2 busy (fullscreen), 3 Direct3D fullscreen, 4 presentation mode, 6 quiet time, 7 fullscreen UWP app
            if (SHQueryUserNotificationState(out int s) == 0 && s is 2 or 3 or 4 or 6 or 7) return true;
        }
        catch { }
        return FocusAssist() > 0;
    }

    /// <summary>Show a notification? Important ones (failures) also show in quiet mode, never when turned off.</summary>
    public static bool Allowed(bool important)
    {
        var s = App.Me?.S;
        if (s != null && !s.Notifications) return false;
        return important || !Quiet();
    }
}

/// <summary>
/// Capture's own notification: a polaroid-style card with a thumbnail of the shot and a short camera flash,
/// shown bottom-right on the monitor under the mouse. Never takes focus, stacks, pauses on hover, auto-hides.
/// </summary>
public sealed class ShotToast : Window
{
    public enum Kind { Screenshot, Video, Audio, Info, Error, Update }

    static readonly List<ShotToast> open = new();
    readonly Kind kind;
    string file;                    // saved file (null: screenshot only on the clipboard)
    readonly BitmapSource image;    // screenshot pixels (for copy / save)
    readonly Grid root;
    readonly Border card, flash;
    readonly Rectangle timeBar;
    readonly StackPanel actions;
    readonly TextBlock title, sub;
    readonly DispatcherTimerEx life;
    readonly bool animate = SystemParameters.ClientAreaAnimation;
    Action updateNow, skipVersion;    // update notification buttons
    public static bool NoAutoHide; // tests: keep it open for the screenshot
    public static Native.RECT? TestArea; // tests: place it inside this (physical pixel) area

    static readonly Brush Paper = Frozen("#FAF8F3"), Ink = Frozen("#22252B"), Faint = Frozen("#7D8089"),
        BtnBg = Frozen("#ECE8DF"), BtnHover = Frozen("#E0DACD"), Accent = Frozen("#7B6CFF"), AccentHover = Frozen("#9084FF"), Rec = Frozen("#FF4D5E");
    static Brush Frozen(string c) { var b = (Brush)new BrushConverter().ConvertFromString(c); b.Freeze(); return b; }

    ShotToast(Kind kind, string titleText, string subText, ImageSource thumb, string badge, string file, BitmapSource image)
    {
        this.kind = kind; this.file = file; this.image = image;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        Topmost = true; ShowInTaskbar = false; ShowActivated = false; ResizeMode = ResizeMode.NoResize; Focusable = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Title = Loc.T("toast.windowTitle");
        UseLayoutRounding = true;
        WindowStartupLocation = WindowStartupLocation.Manual; Left = -32000; Top = -32000; Opacity = 0;

        var body = new StackPanel { Width = 300 };

        // ---- photo ----
        if (thumb != null || kind is Kind.Video or Kind.Audio or Kind.Screenshot)
        {
            var photo = new Grid { Height = 168, Cursor = file != null ? Cursors.Hand : Cursors.Arrow, ClipToBounds = true };
            photo.Children.Add(new Border { Background = Frozen("#15171C"), CornerRadius = new CornerRadius(2) });
            if (thumb != null)
            {
                var img = new Image { Source = thumb, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                photo.Children.Add(img);
            }
            else photo.Children.Add(AudioArt());
            if (!string.IsNullOrEmpty(badge))
            {
                var tag = new Border { Background = Frozen("#C0101216"), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
                tag.Child = new TextBlock { Text = badge, Foreground = Brushes.White, FontSize = 11, FontFamily = new FontFamily("Consolas") };
                photo.Children.Add(tag);
            }
            photo.Children.Add(KindChip());
            flash = new Border { Background = Brushes.White, Opacity = animate ? 0.95 : 0, IsHitTestVisible = false };
            photo.Children.Add(flash);
            photo.MouseLeftButtonUp += (_, _) => { if (this.file != null) OpenFile(); };
            body.Children.Add(photo);
        }

        // ---- caption (written on the polaroid) ----
        var cap = new StackPanel { Margin = new Thickness(2, 10, 2, 0) };
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        if (kind == Kind.Update)
        {
            var logo = new Image { Source = AppIcon.Logo, Width = 30, Height = 30, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
            head.Children.Add(logo);
        }
        else if (kind is Kind.Error or Kind.Info)
            head.Children.Add(new TextBlock { Text = kind == Kind.Error ? "\uE7BA" : "\uE946", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14, Foreground = kind == Kind.Error ? Rec : Accent, Margin = new Thickness(0, 2, 8, 0) });
        title = new TextBlock { Text = titleText, FontFamily = new FontFamily("Segoe Print, Segoe UI"), FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = kind == Kind.Update ? 230 : 270, VerticalAlignment = VerticalAlignment.Center };
        head.Children.Add(title);
        cap.Children.Add(head);
        sub = new TextBlock { Text = subText ?? "", FontSize = 11.5, Foreground = Faint, TextWrapping = TextWrapping.Wrap, MaxHeight = 64, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) };
        if (kind == Kind.Update)
        {
            // "What's new": the release notes in the UI language, scrollable when long
            cap.Children.Add(new TextBlock { Text = Loc.T("update.whatsNew"), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Faint, Margin = new Thickness(0, 8, 0, 2) });
            sub.MaxHeight = double.PositiveInfinity; sub.Foreground = Ink; sub.FontSize = 12;
            cap.Children.Add(new ScrollViewer { Content = sub, MaxHeight = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
        }
        else if (!string.IsNullOrEmpty(subText)) cap.Children.Add(sub);
        body.Children.Add(cap);

        actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 2) };
        body.Children.Add(actions);

        timeBar = new Rectangle { Height = 2, Fill = Accent, Opacity = 0.55, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, -4), RadiusX = 1, RadiusY = 1, Width = 300 };
        body.Children.Add(timeBar);

        card = new Border
        {
            Background = Paper, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 10, 10, 12), Child = body,
            BorderBrush = Frozen("#22000000"), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Direction = 270, Opacity = 0.38 },
            RenderTransformOrigin = new Point(0.5, 0.5),
        };
        bool onPhoto = flash != null;
        Brush closeBg = onPhoto ? Frozen("#99101216") : Brushes.Transparent, closeHover = onPhoto ? Frozen("#DD101216") : BtnBg;
        var dot = new Ellipse { Fill = closeBg };
        var close = new Grid { Width = 22, Height = 22, Cursor = Cursors.Hand, ToolTip = Loc.T("common.close"), Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, onPhoto ? 20 : 18, onPhoto ? 20 : 16, 0) };
        close.Children.Add(dot);
        close.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M7,7 L15,15 M15,7 L7,15"), Stroke = onPhoto ? Brushes.White : Faint, StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        close.MouseEnter += (_, _) => dot.Fill = closeHover;
        close.MouseLeave += (_, _) => dot.Fill = closeBg;
        close.MouseLeftButtonUp += (_, e) => { e.Handled = true; Dismiss(); };

        root = new Grid { Margin = new Thickness(18, 14, 18, 22) };
        root.Children.Add(card);
        root.Children.Add(close);
        Content = root;

        BuildActions();
        life = new DispatcherTimerEx(TimeSpan.FromSeconds(kind == Kind.Update ? 25 : kind == Kind.Error ? 10 : 7), p => timeBar.Width = 300 * (1 - p), () => Dismiss());
        MouseEnter += (_, _) => life.Pause();
        MouseLeave += (_, _) => life.Resume();
        SourceInitialized += (_, _) => NoActivate();
        Loaded += (_, _) => { PlaceAll(); Appear(); if (!NoAutoHide) life.Start(); };
    }

    // ---------- content ----------
    UIElement KindChip()
    {
        var chip = new Border { Background = Frozen("#C0101216"), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 7, 2), Margin = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        if (kind == Kind.Video)
        {
            sp.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = Rec, VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = "REC", Foreground = Brushes.White, FontSize = 10, FontWeight = FontWeights.SemiBold, Margin = new Thickness(5, 0, 0, 0) });
        }
        else
            sp.Children.Add(new TextBlock { Text = kind == Kind.Audio ? "\uE8D6" : "\uE722", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 11, Foreground = Brushes.White, Margin = new Thickness(0, 1, 0, 0) });
        chip.Child = sp;
        return chip;
    }

    static UIElement AudioArt()
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var rnd = new Random(7);
        for (int i = 0; i < 28; i++)
        {
            double h = 10 + 60 * Math.Abs(Math.Sin(i * 0.55)) * (0.5 + rnd.NextDouble() * 0.5);
            sp.Children.Add(new Rectangle { Width = 4, Height = h, RadiusX = 2, RadiusY = 2, Margin = new Thickness(2, 0, 2, 0), Fill = Frozen("#9A7BFF"), VerticalAlignment = VerticalAlignment.Center });
        }
        return sp;
    }

    void BuildActions()
    {
        actions.Children.Clear();
        if (kind is Kind.Info or Kind.Error) { actions.Visibility = Visibility.Collapsed; return; }
        if (kind == Kind.Update)
        {
            actions.Children.Add(Btn(Loc.T("update.update"), "\uE896", true, () => { Dismiss(); updateNow?.Invoke(); }));
            actions.Children.Add(Btn(Loc.T("update.later"), "\uE823", false, Dismiss));
            actions.Children.Add(Btn(Loc.T("update.skip"), "\uE711", false, () => { skipVersion?.Invoke(); Dismiss(); }));
            return;
        }
        if (file != null)
        {
            actions.Children.Add(Btn(Loc.T("toast.open"), "\uE8E5", true, OpenFile));
            actions.Children.Add(Btn(Loc.T("toast.copy"), "\uE8C8", false, CopyIt));
            actions.Children.Add(Btn(null, "\uED25", false, () => { App.ShowInFolder(file); Dismiss(); }, Loc.T("toast.showFolder")));
            if (kind is Kind.Video or Kind.Audio && CutlineLocator.Find() is { } cut)
                actions.Children.Add(Btn(null, "\uE8C6", false, () => OpenInCutline(cut), Loc.T("toast.cutline")));
        }
        else if (image != null)
        {
            // Only on the clipboard: offer to keep it as a file too
            actions.Children.Add(Btn(Loc.T("toast.save"), "\uE74E", true, SaveShot));
            actions.Children.Add(Btn(Loc.T("toast.copy"), "\uE8C8", false, CopyIt));
        }
    }

    Button Btn(string text, string icon, bool primary, Action a, string tip = null)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = icon, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        if (text != null) sp.Children.Add(new TextBlock { Text = text, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var b = new Button
        {
            Content = sp, Height = 28, MinWidth = text == null ? 32 : 0, Padding = new Thickness(text == null ? 0 : 11, 0, text == null ? 0 : 12, 0), Margin = new Thickness(0, 0, 6, 0),
            Focusable = false, Cursor = Cursors.Hand, FontSize = 12, FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = primary ? Brushes.White : Ink, ToolTip = tip,
        };
        b.Template = PillTemplate(primary ? Accent : BtnBg, primary ? AccentHover : BtnHover, 7);
        b.Click += (_, _) => { try { a(); } catch (Exception ex) { Log.Write("Notification action: " + ex.Message); } };
        return b;
    }

    static ControlTemplate PillTemplate(Brush bg, Brush hover, double radius)
    {
        var t = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border), "b");
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        bd.SetValue(Border.BackgroundProperty, bg);
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        t.VisualTree = bd;
        var tr = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        tr.Setters.Add(new Setter(Border.BackgroundProperty, hover, "b"));
        t.Triggers.Add(tr);
        return t;
    }

    // ---------- actions ----------
    void OpenFile()
    {
        if (file == null || !File.Exists(file)) return;
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
        Dismiss();
    }

    void CopyIt()
    {
        bool ok;
        if (image != null) ok = AnnotateWindow.CopyToClipboard(image);
        else
        {
            ok = false;
            for (int i = 0; i < 4 && !ok; i++)
            {
                try { Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { file }); ok = true; }
                catch { Thread.Sleep(60); }
            }
        }
        title.Text = Loc.T(ok ? "toast.copied" : "annot.copyFailed");
        life.Restart();
    }

    void SaveShot()
    {
        var dir = App.Me?.S?.OutputDir ?? Settings.DefaultOutputDir;
        var path = Exporter.UniquePath(dir, Loc.F("file.screenshot", DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss")), ".png");
        AnnotateWindow.SaveImage(image, path);
        Log.Write("Screenshot saved from notification: " + path);
        file = path;
        title.Text = Loc.T("toast.shotSaved");
        sub.Text = System.IO.Path.GetFileName(path);
        if (sub.Parent == null) ((StackPanel)title.Parent).Children.Add(sub);
        BuildActions();
        life.Restart();
    }

    void OpenInCutline(string cut)
    {
        Process.Start(new ProcessStartInfo(cut, Ff.Q(file)) { UseShellExecute = false, WorkingDirectory = System.IO.Path.GetDirectoryName(cut) });
        Dismiss();
    }

    // ---------- window behaviour ----------
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr h, int idx);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr h, int idx, IntPtr v);

    /// <summary>Never activates, not in the taskbar or Alt+Tab.</summary>
    void NoActivate()
    {
        var h = new WindowInteropHelper(this).Handle;
        long ex = (long)GetWindowLongPtr(h, -20);
        ex |= 0x08000000 /*NOACTIVATE*/ | 0x80 /*TOOLWINDOW*/;
        SetWindowLongPtr(h, -20, (IntPtr)ex);
    }

    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    /// <summary>Stacks all open notifications bottom-right on the monitor under the mouse (physical pixels).</summary>
    static void PlaceAll()
    {
        // The window has a transparent shadow margin (18 left/right, 14 top, 22 bottom DIP):
        // keep the card 8 DIP above the taskbar, 8 DIP from the screen edge and 8 DIP from the next card.
        var area = TestArea ?? Native.MonitorUnderCursor().Work;
        int? bottom = null;
        foreach (var t in open)
        {
            var h = t.Handle;
            if (h == IntPtr.Zero || t.ActualWidth <= 0) continue;
            var dpi = VisualTreeHelper.GetDpi(t);
            double k = dpi.DpiScaleY;
            int w = (int)Math.Ceiling(t.ActualWidth * dpi.DpiScaleX), hh = (int)Math.Ceiling(t.ActualHeight * k);
            int b = bottom ?? area.Bottom + (int)(14 * k);
            Native.MoveWindowTo(t, area.Right - w + (int)(10 * dpi.DpiScaleX), b - hh);
            bottom = b - hh + (int)(28 * k);
        }
    }

    void Appear()
    {
        if (!animate) { Opacity = 1; return; }
        // Polaroid toss: slide up, settle from a small tilt; the photo flashes white like a camera
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var tg = new TransformGroup();
        var rot = new RotateTransform(-4); var tr = new TranslateTransform(0, 26);
        tg.Children.Add(rot); tg.Children.Add(tr);
        card.RenderTransform = tg;
        Opacity = 0;
        BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
        tr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease });
        rot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(520)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.6 } });
        flash?.BeginAnimation(OpacityProperty, new DoubleAnimation(0.95, 0, TimeSpan.FromMilliseconds(550)) { BeginTime = TimeSpan.FromMilliseconds(60), EasingFunction = new QuadraticEase() });
    }

    public void Dismiss()
    {
        life.Stop();
        if (!animate || !IsLoaded) { Close(); return; }
        var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        a.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, a);
    }

    protected override void OnClosed(EventArgs e)
    {
        open.Remove(this);
        PlaceAll();
        base.OnClosed(e);
        App.Me?.ScheduleTrim();
    }

    /// <summary>Close every notification at once (before a new screenshot or recording, so none is captured).</summary>
    public static void CloseAll() { foreach (var t in open.ToList()) t.Close(); }

    static ShotToast Present(ShotToast t)
    {
        open.Insert(0, t);
        t.Show();
        return t;
    }

    // ---------- entry points ----------
    /// <summary>After a screenshot: path null = only copied to the clipboard.</summary>
    public static ShotToast Screenshot(BitmapSource bmp, string path, bool copied)
    {
        if (!NotifyPolicy.Allowed(false)) return null;
        string t = path == null ? Loc.T(copied ? "toast.shotCopied" : "annot.copyFailed") : Loc.T("toast.shotSaved");
        string s = (path != null ? System.IO.Path.GetFileName(path) + "  ·  " : "") + $"{bmp.PixelWidth} × {bmp.PixelHeight}"
                   + (path != null && copied ? "\n" + Loc.T("annot.alsoCopied") : "");
        return Present(new ShotToast(Kind.Screenshot, t, s, Thumb(bmp), null, path, bmp));
    }

    /// <summary>After a recording was saved: a frame from the middle of the file as the photo.</summary>
    public static async Task<ShotToast> Recording(string path, double seconds, bool hasVideo, double? hdrSdrNits = null)
    {
        if (!NotifyPolicy.Allowed(false) || !File.Exists(path)) return null;
        ImageSource thumb = null;
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        bool video = hasVideo && ext is not (".mp3" or ".m4a" or ".wav" or ".flac" or ".ogg" or ".opus");
        if (ext == ".png") thumb = LoadThumb(path);
        else if (video) thumb = await VideoFrame(path, seconds, hdrSdrNits);
        var size = new FileInfo(path).Length;
        string badge = ext == ".png" ? null : FormatTime(seconds);
        string s = System.IO.Path.GetFileName(path) + "  ·  " + Loc.F("toast.size", size / 1048576.0);
        var kind = ext == ".png" ? Kind.Screenshot : video ? Kind.Video : Kind.Audio;
        return Present(new ShotToast(kind, Loc.T(kind == Kind.Audio ? "toast.audioSaved" : "toast.recSaved"), s, thumb, badge, path, null));
    }

    /// <summary>"Capture 0.0.2 is ready" with What's new and Update / Later / Skip this version.</summary>
    public static ShotToast Update(string version, string notes, Action updateNow, Action skip)
    {
        var t = new ShotToast(Kind.Update, Loc.F("update.ready", "Capture", version), string.IsNullOrWhiteSpace(notes) ? Loc.T("update.noNotes") : notes.Trim(), null, null, null, null);
        t.updateNow = updateNow; t.skipVersion = skip;
        return Present(t);
    }

    /// <summary>Plain message (replaces the old tray balloons). Important ones also show in quiet mode.</summary>
    public static ShotToast Message(string titleText, string text, bool error)
    {
        if (!NotifyPolicy.Allowed(error)) return null;
        return Present(new ShotToast(error ? Kind.Error : Kind.Info, titleText, text, null, null, null, null));
    }

    static string FormatTime(double s) { var t = TimeSpan.FromSeconds(Math.Max(0, s)); return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss"); }

    static BitmapSource Thumb(BitmapSource src)
    {
        double k = Math.Min(1, 640.0 / Math.Max(1, src.PixelWidth));
        if (k >= 1) return src;
        var t = new TransformedBitmap(src, new ScaleTransform(k, k));
        var wb = new WriteableBitmap(t); wb.Freeze();
        return wb;
    }

    static BitmapImage LoadThumb(string path)
    {
        try
        {
            var b = new BitmapImage();
            b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.DecodePixelWidth = 640; b.UriSource = new Uri(path); b.EndInit(); b.Freeze();
            return b;
        }
        catch { return null; }
    }

    static async Task<ImageSource> VideoFrame(string video, double seconds, double? hdrSdrNits)
    {
        try
        {
            var dir = System.IO.Path.Combine(AppPaths.Cache, "thumbs");
            Directory.CreateDirectory(dir);
            foreach (var old in Directory.GetFiles(dir)) try { File.Delete(old); } catch { }
            var jpg = System.IO.Path.Combine(dir, Guid.NewGuid().ToString("N") + ".jpg");
            var at = Ff.F(Math.Max(0, seconds / 3));
            await Ff.RunAsync($"-y -ss {at} -i {Ff.Q(video)} -frames:v 1 -vf \"{(hdrSdrNits is { } nits ? Ff.ToneMap(nits) + "," : "")}scale=640:-2\" -q:v 4 {Ff.Q(jpg)}");
            var img = File.Exists(jpg) ? LoadThumb(jpg) : null;
            try { File.Delete(jpg); } catch { }
            return img;
        }
        catch (Exception ex) { Log.Write("Notification thumbnail: " + ex.Message); return null; }
    }
}

/// <summary>Auto-hide timer that can pause (hover) and reports progress for the time bar.</summary>
sealed class DispatcherTimerEx
{
    readonly TimeSpan total;
    readonly Action<double> progress;
    readonly Action done;
    readonly System.Windows.Threading.DispatcherTimer t = new(System.Windows.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
    TimeSpan used; DateTime from; bool running;

    public DispatcherTimerEx(TimeSpan total, Action<double> progress, Action done)
    {
        this.total = total; this.progress = progress; this.done = done;
        t.Tick += (_, _) =>
        {
            var e = used + (DateTime.Now - from);
            double p = Math.Clamp(e.TotalMilliseconds / total.TotalMilliseconds, 0, 1);
            progress(p);
            if (p >= 1) { Stop(); done(); }
        };
    }

    public void Start() { if (running) return; from = DateTime.Now; running = true; t.Start(); }
    public void Pause() { if (!running) return; used += DateTime.Now - from; running = false; t.Stop(); }
    public void Resume() => Start();
    public void Stop() { running = false; t.Stop(); }
    public void Restart() { used = TimeSpan.Zero; progress(0); if (running) from = DateTime.Now; }
}
