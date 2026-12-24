using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Capture;

public partial class App : Application
{
    public const string ArgTray = "--tray";
    public static App Me => Current as App;
    public Settings S;
    public RecordingSession Session { get; private set; }
    public bool Busy { get; private set; }
    public string LastMessage;
    public uint SelectedWindow;
    public List<string> HotkeyErrors { get; } = new();
    public event Action StateChanged;

    TrayIcon tray;
    WindowIcon iconIdle, iconRec;
    MainWindow main;
    PillWindow pill;
    RegionFrame frame;
    CountdownWindow countdown;
    DispatcherTimer tick;
    readonly List<ReviewWindow> reviews = new();
    ShotSession shot;
    bool quitting;

    public MainWindow Main => main;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // the app's own menu. Avalonia looks for it only once, right after this method; later it would show "About Avalonia" instead
        // and it must stay this very menu object (see BuildMenu)
        appSettings = MenuItem(OpenSettings); appSettings.Header = Loc.T("tray.settings");
        NativeMenu.SetMenu(this, new NativeMenu { appSettings });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
        {
            Dispatcher.UIThread.UnhandledException += (_, e) => { Log.Write("Error: " + e.Exception); e.Handled = true; };
            TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("Error: " + e.Exception); e.SetObserved(); };
            life.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            // logging out or restarting is only held up when something would be lost
            life.ShutdownRequested += (_, e) => { if (quitting || Session == null && !Busy && reviews.All(r => r.Saved)) return; e.Cancel = true; Dispatcher.UIThread.Post(Quit); };
            life.Exit += (_, _) => { tray?.Dispose(); Hotkey.Clear(); Engine.Restart(); if (Session == null) TakeFiles.DeleteAllTakes(); };
            Log.Write($"Started: {Environment.ProcessPath} {MacUpdate.Version} on macOS {MacNative.SystemVersion}");

            S = Settings.Load(); S.FillDefaults();
            if (S.FirstRun) S.Save();
            LoginItem.AtStart();
            MacSystem.NoNap();
            TakeFiles.CleanupOldTakes();
            Engine.Stopped += (code, message) => Dispatcher.UIThread.Post(() => CaptureEnded(code, message));
            Engine.Died += () => Dispatcher.UIThread.Post(() => CaptureEnded("helperGone", ""));
            Engine.Slow += (fps, wanted) => Dispatcher.UIThread.Post(() => TooSlow(fps, wanted));

            iconIdle = Icon("menubar.png"); iconRec = Icon("menubar-rec.png");
            tray = new TrayIcon { Icon = iconIdle, Menu = BuildMenu() };   // the menu before SetIcons, see BuildMenu
            MacOSProperties.SetIsTemplateIcon(tray, true);
            TrayIcon.SetIcons(this, new TrayIcons { tray });
            Hotkey.Pressed += OnHotkey;
            RegisterHotkeys();
            tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            tick.Tick += (_, _) => { if (Session == null) tick.Stop(); else { pill?.UpdateTime(); TrayState(); } };
            StateChanged += TrayState;
            TrayState();

            _ = Prepare();
            bool hidden = life.Args?.Contains(ArgTray) == true;
            if (!hidden) ShowMain(); else MacSystem.StepBack();
            MacUpdate.AtStart();
            // Capture can run for weeks; the check itself asks at most once a day (this constructor starts the timer)
            _ = new DispatcherTimer(TimeSpan.FromHours(3), DispatcherPriority.Background, (_, _) => _ = MacUpdate.AutoCheck());
            // a second start (another copy, "open -n") brings up this one
            OneInstance.Watch(ShowMain);
            // another keyboard layout may have the letters of the shortcuts on other keys
            MacSystem.WatchKeyboardLayout(RegisterHotkeys);
            DispatcherTimer.RunOnce(() => _ = MacUpdate.AutoCheck(), TimeSpan.FromSeconds(hidden ? 60 : 8));
            // Capture was opened again (Finder, Launchpad) while it is running
            if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime act) act.Activated += (_, e) => { if (e.Kind == ActivationKind.Reopen) ShowMain(); };
        }
        base.OnFrameworkInitializationCompleted();
    }

    static WindowIcon Icon(string name) { using var s = AssetLoader.Open(new Uri("avares://Capture/" + name)); return new WindowIcon(s); }

    static Bitmap logo;
    public static Bitmap Logo { get { if (logo == null) { using var s = AssetLoader.Open(new Uri("avares://Capture/Assets/Capture-512.png")); logo = Bitmap.DecodeToWidth(s, 96); } return logo; } }

    async Task Prepare()
    {
        if (!Ff.Available) { Log.Write("ffmpeg is missing in the package"); return; }
        if (string.IsNullOrEmpty(S.DetectedEncoder))
        {
            var enc = await Task.Run(() => Ff.DetectEncoder());
            if (enc != null) { S.DetectedEncoder = enc; S.Save(); }
        }
        await Permissions.Check();
    }

#if LOCAL_TESTS
    internal NativeMenu TestMenu;
    internal string TestMenuText => string.Join(" | ", TestMenu.Items.OfType<NativeMenuItem>().Where(i => i.IsVisible).Select(i => i.Header + (i.Gesture is { } g ? "   " + Hotkey.Show(Hotkey.From(g.KeyModifiers, g.Key, Enum.Parse<Avalonia.Input.PhysicalKey>(g.Key.ToString()))) : "") + (i.IsEnabled ? "" : " (off)")));
    internal void TestStart(Settings s) { S = s; s.FillDefaults(); TestMenu = BuildMenu(); StateChanged += TrayState; TrayState(); tick ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) }; Engine.Stopped += (c, m) => Dispatcher.UIThread.Post(() => CaptureEnded(c, m)); Engine.Died += () => Dispatcher.UIThread.Post(() => CaptureEnded("helperGone", "")); Engine.Slow += (f, n) => Dispatcher.UIThread.Post(() => TooSlow(f, n)); }
    internal ReviewWindow LastReview => reviews.LastOrDefault();
    internal PillWindow Pill => pill;
    internal RegionFrame Frame => frame;
    internal CountdownWindow Countdown => countdown;
    internal ShotSession Shot => shot;
    internal CaptureTarget LastTarget;
    internal void TestHotkey(int id) => OnHotkey(id);
#endif

    /// <summary>Changes the language: the main window and the menu switch immediately.</summary>
    public void ChangeLanguage(string lang)
    {
        S.Language = lang; S.Save();
        Loc.Init(lang);
        TrayState();
        if (main == null) return;
        var at = main.Position;
        main.Close();
        ShowMain(); main.OpenSettings(); main.Position = at;
    }

    // ---------- shortcuts ----------

    public void RegisterHotkeys()
    {
        HotkeyErrors.Clear(); Hotkey.Clear();
        int n = 0;
        foreach (var k in new[] { S.HotkeyToggle, S.HotkeyAudio, S.HotkeyShow, S.HotkeyShot })
        {
            n++;
            if (!string.IsNullOrWhiteSpace(k) && !Hotkey.Register(n, k)) HotkeyErrors.Add(Hotkey.Show(k));
        }
        if (HotkeyErrors.Count > 0) Log.Write("Shortcuts not available: " + string.Join(", ", HotkeyErrors));
    }

    void OnHotkey(int id)
    {
        switch (id)
        {
            case 1: _ = Toggle(null); break;
            case 2: _ = Toggle(SourceKind.Audio); break;
            case 3: ShowMain(); break;
            case 4: _ = TakeScreenshot(); break;
        }
    }

    async Task Toggle(SourceKind? kind)
    {
        if (countdown != null) { countdown.Cancel(); return; }
        if (waiting && kind == null) { RegionSelector.ConfirmOpen(); return; }   // the shortcut again: this area is right, start
        if (Busy) return;
        if (Session != null) await StopRecording(); else await StartRecording(kind, null);
    }

    // ---------- windows and menu ----------

    public void ShowMain()
    {
        if (main == null)
        {
            main = new MainWindow();
            main.Closed += (_, _) => main = null;
            main.PlaceTopRight();
            main.Show();
        }
        if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
        main.Activate();
        Session?.HideWindows();
        _ = Permissions.Check();
    }

    NativeMenuItem appSettings, miStop, miAbort, miStart, miAudio, miShot, miOpen, miSettings, miFolder, miHub, miQuit, miUnsaved;

    static NativeMenuItem MenuItem(Action act) { var i = new NativeMenuItem(); i.Click += (_, _) => act(); return i; }
    void OpenSettings() { ShowMain(); main?.OpenSettings(); }

    /// <summary>
    /// The menu bar menu, made once with every item it can ever have. Avalonia ties the first menu object to the icon for good:
    /// another one ends the app with "The menu being updated does not match". So TrayState only changes texts, visible and enabled.
    /// </summary>
    NativeMenu BuildMenu() => new()
    {
        (miStop = MenuItem(() => _ = StopRecording())), (miAbort = MenuItem(() => _ = AbortRecording())),
        (miStart = MenuItem(() => _ = StartRecording(null, null))), (miAudio = MenuItem(() => _ = StartRecording(SourceKind.Audio, null))),
        (miShot = MenuItem(async () => { await Task.Delay(300); await TakeScreenshot(); })),
        new NativeMenuItemSeparator(),
        (miUnsaved = MenuItem(ShowUnsaved)),
        (miOpen = MenuItem(ShowMain)), (miSettings = MenuItem(OpenSettings)), (miFolder = MenuItem(() => Files.OpenFolder(S.OutputDir))),
        new NativeMenuItemSeparator(),
        (miHub = MenuItem(Files.OpenHub)), (miQuit = MenuItem(Quit)),
    };

    /// <summary>Without a Dock icon a window behind others is hard to find again.</summary>
    void ShowUnsaved()
    {
        if (reviews.LastOrDefault(r => !r.Saved) is not { } w) return;
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
    }

    /// <summary>A recording was saved, or its window closed.</summary>
    public void ReviewsChanged() => TrayState();

    bool? iconShowsRec;
    void TrayState()
    {
        if (miQuit == null) return;
        bool rec = Session != null;
        void Set(NativeMenuItem i, string text, string key = null, bool shown = true, bool on = true)
        {
            // the shortcut in a column of its own; keys that a menu can't show stay in the text
            var g = Hotkey.Gesture(key);
            i.Gesture = g; i.Header = g != null || string.IsNullOrEmpty(key) ? text : text + "   " + Hotkey.Show(key);
            i.IsVisible = shown; i.IsEnabled = on;
        }
        Set(miStop, Loc.T("mac.tray.stop"), S.HotkeyToggle, rec, !Busy);
        Set(miAbort, Loc.T("tray.abort"), null, rec, !Busy);
        Set(miStart, Loc.T("tray.start"), S.HotkeyToggle, !rec, !Busy);
        Set(miAudio, Loc.T("tray.audio"), S.HotkeyAudio, !rec, !Busy);
        Set(miShot, Loc.T("tray.shot"), S.HotkeyShot, !rec, !Busy);
        Set(miUnsaved, Loc.T("mac.tray.unsaved"), null, reviews.Any(r => !r.Saved));
        Set(miOpen, Loc.T("tray.open"), S.HotkeyShow);
        Set(miSettings, Loc.T("tray.settings"));
        Set(miFolder, Loc.T("common.openFolder"));
        Set(miHub, "Creaps Hub", null, Files.HubInstalled);
        Set(miQuit, Loc.T("tray.quit"));
        if (appSettings != null) appSettings.Header = Loc.T("tray.settings");
        if (tray == null) return;
        tray.ToolTipText = rec ? Loc.F("tray.recordingTip", Session.Elapsed.ToString(@"hh\:mm\:ss"), "") : Loc.T("tray.ready");
        if (iconShowsRec == rec) return;
        iconShowsRec = rec;
        tray.Icon = rec ? iconRec : iconIdle;
        MacOSProperties.SetIsTemplateIcon(tray, true);
    }

    public void Notify(string title, string text, bool error = false) => ShotToast.Message(title, text, error);

    // ---------- permissions ----------

    /// <summary>
    /// Before anything that needs the screen. The first time macOS asks itself; after that only System Settings helps, so say what to
    /// do and offer to open it. False: not allowed (yet).
    /// </summary>
    async Task<bool> ScreenAllowed()
    {
        await Permissions.Check();
        if (Permissions.Screen) return true;
        // after an update the main window explains what to do; asking alone wouldn't help
        if (Permissions.Lost) { LastMessage = Loc.T("mac.access.lostTitle"); ShowMain(); return false; }
        await Permissions.AskScreen();
        if (Permissions.Screen) return true;
        LastMessage = Loc.T("mac.err.noScreenPermission");
        // the first time macOS' own question is on the screen now: don't put a second one over it, the main window explains the rest
        if (!S.ScreenAsked) { S.ScreenAsked = true; S.Save(); ShowMain(); return false; }
        if (await Dialog.Show(main, Loc.T("mac.access.screenTitle"), Loc.T("mac.access.screenText"), Loc.T("mac.access.open"), Loc.T("common.cancel"))) Permissions.OpenScreenSettings();
        return false;
    }

    // ---------- recording ----------

    public static CaptureTarget RegionTarget(Rect r)
    {
        var d = MacNative.DisplayAt(r.Center);
        return new CaptureTarget { Kind = SourceKind.Region, Region = r, Display = d, Title = Loc.F("src.regionSize", Math.Round(r.Width * d.Scale), Math.Round(r.Height * d.Scale)) };
    }

    /// <summary>The last chosen area, if its display is still there.</summary>
    public Rect? SavedRegion
    {
        get
        {
            if (S.RegionW <= 0) return null;
            var r = new Rect(S.RegionX, S.RegionY, S.RegionW, S.RegionH);
            return MacNative.Displays().Any(d => d.Bounds.Contains(r)) ? r : null;
        }
    }

    async Task<CaptureTarget> ResolveTarget(SourceKind? forced, CaptureTarget given)
    {
        if (given != null) return given;
        switch (forced?.ToString().ToLowerInvariant() ?? S.Source)
        {
            case "audio": return new CaptureTarget { Kind = SourceKind.Audio };
            case "all": return new CaptureTarget { Kind = SourceKind.All };
            case "region": return null;   // the area must be confirmed first, also one left from before
            case "window":
                // with the shortcut: the front window; the list has it first
                var wins = await RecordingSession.Windows();
                var w = wins.FirstOrDefault() ?? throw new Exception(Loc.T("err.noWindow"));
                return WindowTarget(w);
            default:
                var all = MacNative.Displays();
                return new CaptureTarget { Kind = SourceKind.Screen, Display = all.FirstOrDefault(d => d.Id.ToString() == S.ScreenDevice) ?? all[0] };
        }
    }

    public static CaptureTarget WindowTarget(MacWindow w) => new() { Kind = SourceKind.Window, Window = w.Id, Title = w.Name, WindowBounds = w.Bounds };

    static MacDisplay HomeOf(CaptureTarget t) => t.Kind switch
    {
        SourceKind.Screen or SourceKind.Region => t.Display,
        SourceKind.Window => MacNative.DisplayAt(t.WindowBounds.Center),
        _ => MacNative.DisplayUnderMouse(),
    };

    bool picking;   // the area selector covers the screen: shortcuts must not start anything behind it
    bool waiting;   // it shows the area of the recording that is about to start and waits for the user's OK

    /// <summary>record: the recording starts as soon as the area is confirmed (Start button, Return or the recording shortcut).</summary>
    public async Task<bool> PickRegion(bool record = false)
    {
        if (picking) return false;
        picking = true; waiting = record;
        try { return await PickNow(record); } finally { picking = waiting = false; }
    }

    async Task<bool> PickNow(bool record)
    {
        bool hadMain = main != null;
        main?.Hide();
        await Task.Delay(150);
        var r = await RegionSelector.Pick(SavedRegion, record, Hotkey.Show(S.HotkeyToggle));
        if (r is { } v) { S.RegionX = (int)v.X; S.RegionY = (int)v.Y; S.RegionW = (int)v.Width; S.RegionH = (int)v.Height; S.Save(); }
        if (hadMain && main != null && !(record && r != null)) { main.Show(); main.Activate(); }
        StateChanged?.Invoke();
        return r != null;
    }

    public async Task StartRecording(SourceKind? forced, CaptureTarget given)
    {
        if (Busy || Session != null || shot != null || picking) return;
        Busy = true; LastMessage = null; endedEarly = null; StateChanged?.Invoke();
        ShotToast.CloseAll();   // keep notifications out of the recording
        RecordingSession sess = null;
        try
        {
            if (!Ff.Available) throw new Exception(Loc.T("err.noFfmpeg"));
            bool audioOnly = (given?.Kind ?? forced) == SourceKind.Audio || given == null && forced == null && S.Source == "audio";
            // the sound of the Mac needs the screen permission as well; with a microphone "audio only" also works without it
            if (!audioOnly || S.SysAudio && !S.Mic) { if (!await ScreenAllowed()) return; } else await Permissions.Check();
            if (S.Mic && Permissions.Mic == Access.Ask) await Permissions.AskMic();
            var target = await ResolveTarget(forced, given);
            if (target == null)
            {
                // area: show the one from before (or let the user draw one) and wait for the OK
                if (!await PickRegion(record: true) || SavedRegion is not { } area) return;
                target = RegionTarget(area);
            }
            main?.Close();
            if (S.CountdownOn)
            {
                bool go = await CountdownWindow.Run(3, HomeOf(target), w => countdown = w);
                countdown = null;
                if (!go) { LastMessage = Loc.T("main.countdownCancelled"); return; }
            }
            sess = new RecordingSession(S, target);
#if LOCAL_TESTS
            LastTarget = target;
#endif
            // our windows first: the engine can only leave out what it finds when it starts
            if (S.ShowIndicator) { pill = new PillWindow(sess, target, HomeOf(target)); pill.Open(); }
            if (target.Kind == SourceKind.Region) { frame = new RegionFrame(target.Region); frame.Open(); }
            await sess.StartAsync();
            Session = sess;
            // the choice was for this recording; the next one starts from the standard source again
            if (!S.RememberChoices && forced == null) { S.ForgetSource(); S.Save(); }
            pill?.Recording();
            if (!string.IsNullOrEmpty(sess.Warning)) Notify(Loc.T("toast.warnTitle"), sess.Warning.Trim(), true);
            tick.Start();
        }
        catch (Exception ex)
        {
            Log.Write("Could not start: " + ex);
            LastMessage = ex.Message;
            CloseIndicators();
            if (sess != null) await sess.AbortAsync();
            await Dialog.Show(null, Loc.T("err.startFailed"), ex.Message);
        }
        finally { Busy = false; StateChanged?.Invoke(); }
        if (endedEarly is { } early) { endedEarly = null; CaptureEnded(early.code, early.message); }
    }

    void CloseIndicators() { pill?.Close(); pill = null; frame?.Close(); frame = null; }

    /// <summary>During the recording, so that the user can still do something about it. The note stays out of the picture.</summary>
    void TooSlow(int fps, int wanted)
    {
        Log.Write($"Too slow: about {fps} of {wanted} pictures a second");
        if (Session != null || Busy) Notify(Loc.T("mac.slow.title"), Loc.F("mac.slow.now", fps, wanted) + " " + Loc.T(wanted > 30 ? "mac.slow.tip60" : "mac.slow.tip"), true);
    }

    (string code, string message)? endedEarly;

    /// <summary>macOS or the engine ended the recording (Stop Sharing, a display was unplugged…): keep what was recorded and say so.</summary>
    async void CaptureEnded(string code, string message)
    {
        if (Session == null) { if (Busy) endedEarly = (code, message); return; }
        if (Busy) return;
        Log.Write($"The capture ended by itself: {code} {message}");
        await StopRecording();
        Notify(Loc.T("mac.ended.title"), Loc.T(code switch { "helperGone" => "mac.ended.crash", "encoder" => "mac.ended.disk", _ => "mac.ended.text" }), true);
    }

    public async Task StopRecording()
    {
        if (Busy || Session == null) return;
        Busy = true; StateChanged?.Invoke();
        tick.Stop();
        pill?.SetBusy();
        try
        {
            var sess = Session;
            var take = await sess.StopAsync();
            Session = null;
            CloseIndicators();
            var rv = new ReviewWindow(take, sess.Kept);
            reviews.Add(rv);
            rv.Closed += (_, _) => { reviews.Remove(rv); TrayState(); };
            rv.Show(); rv.Activate();
            if (sess.Problem != null) Notify(Loc.T("toast.warnTitle"), sess.Problem, true);
        }
        catch (Exception ex)
        {
            Log.Write("Stop error: " + ex);
            Session = null;
            CloseIndicators();
            await Dialog.Show(null, Loc.T("err.stopFailed"), ex.Message);
        }
        finally { Busy = false; endedEarly = null; StateChanged?.Invoke(); }
    }

    public async Task AbortRecording()
    {
        if (Busy || Session == null) return;
        Busy = true; tick.Stop();
        await Session.AbortAsync();
        Session = null;
        CloseIndicators();
        Busy = false; endedEarly = null; StateChanged?.Invoke();
    }

    // ---------- screenshots ----------

    /// <summary>Screenshot: freezes all displays, lets the user select an area and draw on it, then copy / save.</summary>
    public async Task TakeScreenshot()
    {
        if (Busy || Session != null || shot != null || picking) return;
        ShotToast.CloseAll();
        Busy = true; LastMessage = null; StateChanged?.Invoke();
        try
        {
            // the picture first (Capture's own windows are left out), questions only if it fails
            List<ShotImage> images;
            try { images = await ShotImage.TakeAll(); }
            catch (EngineException e) when (e.Code == "noScreenPermission") { if (!await ScreenAllowed()) return; images = await ShotImage.TakeAll(); }
            shot = new ShotSession(images);
            shot.Closed += () => shot = null;
            shot.Show();
        }
        catch (Exception ex)
        {
            Log.Write("Screenshot error: " + ex);
            LastMessage = ex is EngineException { Code: "noHelper" } ? Loc.T("mac.err.noHelper") : ex.Message;
            await Dialog.Show(null, Loc.T("err.shotFailed"), LastMessage);
        }
        finally { Busy = false; StateChanged?.Invoke(); }
    }

    // ---------- quit ----------

    public async void Quit()
    {
        if (quitting) return;
        if (Session != null)
        {
            if (!await Dialog.Show(null, Loc.T("mac.quit.recTitle"), Loc.T("mac.quit.recText"), Loc.T("mac.quit.recOk"), Loc.T("mac.keepRecording"), danger: true)) return;
            await AbortRecording();
        }
        foreach (var r in reviews.ToList()) { r.Activate(); if (!await r.TryClose()) return; }   // the user wants to save first
        shot?.Close();
        quitting = true;
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    /// <summary>For the update: false if something is recorded, saved or unsaved right now.</summary>
    public bool Idle => Session == null && !Busy && reviews.Count == 0 && shot == null;
}
