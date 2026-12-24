using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Capture;

public partial class App : Application
{
    public static App Me => (App)Current;
    public static bool Offscreen; // in test mode windows are placed off screen
    public static double TestScale = 1; // and drawn as on a screen with this scaling (1.5 = 150%)
    public Settings S;
    public RecordingSession Session { get; private set; }
    public bool Busy { get; private set; }
    public string LastMessage;
    public IntPtr SelectedWindow;
    public List<string> HotkeyErrors { get; } = new();
    public event Action StateChanged;

    Tray tray;
    KeyHook keyHook;
    Mutex mutex;
    EventWaitHandle showEvt, toggleEvt;
    MainWindow main;
    PillWindow pill;
    RegionFrame frame;
    CountdownWindow countdown;
    RegionSelector waiting;  // the area of the recording that is about to start, waiting for the user's OK
    bool picking;            // the area selector covers the screen: shortcuts must not start anything behind it
    DispatcherTimer tick, trimTimer;
    readonly List<ReviewWindow> reviews = new();
    readonly List<AnnotateWindow> annotators = new();

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;
        DispatcherUnhandledException += (_, ex) => { Log.Write("Error: " + ex.Exception); ex.Handled = true; };
        Native.SetCurrentProcessExplicitAppUserModelID(AppPaths.AppId);

#if LOCAL_TESTS
        if (args.Contains("--test"))
        {
            int code = await SelfTest.Run(args);
            Shutdown(code);
            return;
        }
#endif

        const string id = AppPaths.AppId;
        mutex = new Mutex(true, id, out bool first);
        showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, id + ".Show");
        toggleEvt = new EventWaitHandle(false, EventResetMode.AutoReset, id + ".Toggle");
        var quitEvt = new EventWaitHandle(false, EventResetMode.AutoReset, id + ".Quit");
        var exitEvt = new EventWaitHandle(false, EventResetMode.AutoReset, id + ".Exit");
        if (args.Contains("--quit"))
        {
            // Setup/uninstall: close the running copy (a recording in progress is cancelled)
            if (!first) exitEvt.Set();
            else mutex.ReleaseMutex();
            Shutdown();
            return;
        }
        if (!first && !args.Contains("--toggle") && OtherCopyIsDifferent())
        {
            // A copy started from another file (old version / build folder) is running: if idle, it should quit and let us take over
            Log.Write("A different copy is running; asking it to quit.");
            quitEvt.Set();
            try { first = mutex.WaitOne(5000); } catch (AbandonedMutexException) { first = true; }
            if (!first) Log.Write("The other copy did not quit (it may be recording or have a window open).");
        }
        if (!first)
        {
            (args.Contains("--toggle") ? toggleEvt : showEvt).Set();
            Shutdown();
            return;
        }
        ownsInstance = true;
        ThreadPool.RegisterWaitForSingleObject(quitEvt, (_, _) => Dispatcher.BeginInvoke(QuitIfIdle), null, -1, false);
        ThreadPool.RegisterWaitForSingleObject(exitEvt, (_, _) => Dispatcher.BeginInvoke(ForceQuit), null, -1, false);
        Log.Write($"Started: {Environment.ProcessPath} ({File.GetLastWriteTime(Environment.ProcessPath ?? ""):yyyy-MM-dd HH:mm})");
        ThreadPool.RegisterWaitForSingleObject(showEvt, (_, _) => Dispatcher.BeginInvoke(ShowMain), null, -1, false);
        ThreadPool.RegisterWaitForSingleObject(toggleEvt, (_, _) => Dispatcher.BeginInvoke(() => _ = Toggle(null)), null, -1, false);

        S = Settings.Load();
        Loc.Init(S.Language);
        S.FillDefaults();
        if (S.FirstRun && AppPaths.Override == null) ApplyFirstRunDefaults();
        TakeFiles.CleanupOldTakes();

        tray = new Tray();
        tray.LeftClick += () => { if (Session != null) _ = StopRecording(); else ShowMain(); };
        tray.RightClick += ShowTrayMenu;
        tray.Hotkey += OnHotkey;
        RegisterHotkeys();
        tray.SetTip(IdleTip());

        tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        tick.Tick += (_, _) => OnTick();

        // Trim memory regularly while idle
        trimTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(4) };
        trimTimer.Tick += (_, _) => { trimTimer.Stop(); if (!AnyWindowOpen) Native.TrimMemory(); };

        // Download ffmpeg without asking if missing (progress in the tray), then detect the hardware encoder once
        _ = PrepareFfmpeg();
        _ = Updater.AutoCheckAsync();
#if LOCAL_TESTS
        int ut = Array.IndexOf(args, "--updatetest");
        if (ut >= 0 && ut + 1 < args.Length) _ = UpdateE2E.Run(args[ut + 1]);
#endif

        if (!args.Contains("--tray")) ShowMain();
        else ScheduleTrim();
    }

    /// <summary>
    /// Very first start on this PC (no settings file yet): start with Windows, in the tray, so the shortcuts keep working
    /// after a restart. Only once: the settings file written here marks it done, and a user's later choice is never touched.
    /// </summary>
    void ApplyFirstRunDefaults()
    {
        try { if (!Native.GetAutoStart()) Native.SetAutoStart(true); Log.Write("First start: start with Windows (in the tray) turned on."); }
        catch (Exception ex) { Log.Write("First start: could not turn on start with Windows: " + ex.Message); }
        S.Save();
    }

    /// <summary>Prepares ffmpeg (downloads it if needed) and detects the encoder. On failure it only notifies.</summary>
    async Task PrepareFfmpeg()
    {
        if (!Ff.Available)
        {
            Log.Write("ffmpeg not found; downloading.");
            void On(double p, string t) => Dispatcher.BeginInvoke(() =>
            {
                if (Session == null) tray?.SetTip(Loc.F("tray.ffmpegProgress", p * 100));
                if (main != null && !Busy) { LastMessage = t; StateChanged?.Invoke(); }
            });
            FfmpegSetup.Progress += On;
            bool ok;
            try { ok = await FfmpegSetup.EnsureAsync(); }
            finally { FfmpegSetup.Progress -= On; }
            if (Session == null) tray?.SetTip(IdleTip());
            if (!Busy) { LastMessage = ok ? null : Loc.F("ffmpeg.failShort", FfmpegSetup.LastError); StateChanged?.Invoke(); }
            if (!ok) { ShotToast.Message(Loc.T("ffmpeg.failTitle"), FfmpegSetup.LastError ?? "", true); return; }
        }
        if (string.IsNullOrEmpty(S.DetectedEncoder))
        {
            var enc = await Task.Run(() => Ff.DetectEncoder());
            if (enc != null) { S.DetectedEncoder = enc; S.Save(); Log.Write("Encoder: " + enc); }
        }
    }

    /// <summary>Changes the language: the main window and the tray switch immediately.</summary>
    public void ChangeLanguage(string lang)
    {
        S.Language = lang; S.Save();
        Loc.Init(lang);
        Log.Write("Language: " + lang);
        if (Session == null) tray?.SetTip(IdleTip());
        if (main != null)
        {
            main.Close();
            ShowMain();
            main?.OpenSettings();
        }
    }

    static bool OtherCopyIsDifferent()
    {
        try
        {
            var me = Environment.ProcessPath ?? "";
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(me)))
            {
                if (p.Id == Environment.ProcessId) continue;
                string path = "";
                try { path = p.MainModule?.FileName ?? ""; } catch { }
                if (!string.Equals(path, me, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>A new copy wants to take over: quit unless recording or a window is open.</summary>
    void QuitIfIdle()
    {
        if (Session != null || Busy || reviews.Count > 0 || annotators.Count > 0) { Log.Write("Quit request refused: busy."); return; }
        Log.Write("Quitting to make room for the new copy.");
        tray?.Dispose(); tray = null;
        try { mutex?.ReleaseMutex(); } catch { }
        Shutdown();
    }

    /// <summary>Setup/uninstall request: cancel any recording and quit immediately.</summary>
    async void ForceQuit()
    {
        Log.Write("Quitting for setup.");
        try { if (Session != null) { Busy = false; await AbortRecording(); } } catch { }
        foreach (var r in reviews.ToList()) { r.NoConfirm = true; try { r.Close(); } catch { } }
        foreach (var a in annotators.ToList()) { try { a.Close(); } catch { } }
        tray?.Dispose(); tray = null;
        try { mutex?.ReleaseMutex(); } catch { }
        Shutdown();
    }

    bool AnyWindowOpen => main != null || reviews.Count > 0 || annotators.Count > 0;
    public void ScheduleTrim() { trimTimer.Stop(); trimTimer.Start(); }

    string IdleTip() => string.IsNullOrEmpty(S.HotkeyToggle) ? Loc.T("tray.ready") : Loc.F("tray.readyKey", S.HotkeyToggle);

    // ---------- Shortcuts ----------
    bool hookWired;
    public void RegisterHotkeys()
    {
        HotkeyErrors.Clear();
        for (int i = 1; i <= 4; i++) Native.UnregisterHotKey(tray.Handle, i);
        var fallback = new List<(uint, uint, int)>();
        void Reg(int id, string k)
        {
            if (string.IsNullOrWhiteSpace(k)) return;
            if (!Hotkey.TryParse(k, out var m, out var vk)) { HotkeyErrors.Add(k); return; }
            if (!Native.RegisterHotKey(tray.Handle, id, m | Native.MOD_NOREPEAT, vk))
            {
                // Another app holds it: catch it with the keyboard hook anyway
                fallback.Add((m, vk, id));
                Log.Write($"Shortcut is held by another app ({k}); using the keyboard hook.");
            }
        }
        Reg(1, S.HotkeyToggle); Reg(2, S.HotkeyAudio); Reg(3, S.HotkeyShow); Reg(4, S.HotkeyShot);
        if (keyHook == null) keyHook = new KeyHook();
        if (!hookWired) { keyHook.Pressed += OnHotkey; hookWired = true; }
        keyHook.Set(fallback);
        if (HotkeyErrors.Count > 0) Log.Write("Invalid shortcut: " + string.Join(", ", HotkeyErrors));
    }

    /// <summary>Pauses shortcuts while assigning keys; the pressed combination is passed to cb.</summary>
    public void BeginHotkeyCapture(Action<uint, uint> cb)
    {
        for (int i = 1; i <= 4; i++) Native.UnregisterHotKey(tray.Handle, i);
        keyHook ??= new KeyHook();
        keyHook.Set(Array.Empty<(uint, uint, int)>());
        keyHook.BeginCapture(cb);
    }

    public void EndHotkeyCapture()
    {
        keyHook?.EndCapture();
        RegisterHotkeys();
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
        if (waiting != null && kind == null) { waiting.Confirm(); return; } // the shortcut again: this area is right, start
        if (Busy) return;
        if (Session != null) await StopRecording();
        else await StartRecording(kind, null);
    }

    // ---------- Windows ----------
    public void ShowMain()
    {
        Native.CloseTrayOverflow();
        var home = Native.MonitorUnderCursor();
        if (main == null)
        {
            main = new MainWindow { Home = home, ShowActivated = !Offscreen };
            main.Closed += (_, _) => { main = null; ScheduleTrim(); };
            main.Show();
        }
        else if (main.Home?.Device != home.Device) { main.Home = home; main.PlaceBottomRight(); }
        if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
        if (Offscreen) return;
        // Do not stay behind other windows: force focus and bring to the top briefly
        main.Topmost = true;
        Native.ForceForeground(main);
        if (!S.AlwaysOnTop)
        {
            var m = main;
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            t.Tick += (_, _) => { t.Stop(); m.Topmost = S.AlwaysOnTop; };
            t.Start();
        }
    }

    void ShowTrayMenu()
    {
        var m = new ContextMenu();
        MenuItem Item(string h, Action a, string g = null, bool en = true)
        {
            var it = new MenuItem { Header = h, InputGestureText = g ?? "", IsEnabled = en };
            it.Click += (_, _) => a();
            m.Items.Add(it);
            return it;
        }
        if (Session != null)
        {
            Item(Loc.F("tray.stop", Session.Elapsed.ToString(@"hh\:mm\:ss")), () => _ = StopRecording(), S.HotkeyToggle, !Busy);
            Item(Loc.T("tray.abort"), () => _ = AbortRecording(), null, !Busy);
        }
        else
        {
            Item(Loc.T("tray.start"), () => _ = StartRecording(null, null), S.HotkeyToggle, !Busy);
            Item(Loc.T("tray.audio"), () => _ = StartRecording(SourceKind.Audio, null), S.HotkeyAudio, !Busy);
            Item(Loc.T("tray.shot"), async () => { Native.CloseTrayOverflow(); await Task.Delay(200); await TakeScreenshot(); }, S.HotkeyShot, !Busy);
        }
        m.Items.Add(new Separator());
        Item(Loc.T("tray.open"), ShowMain, S.HotkeyShow);
        Item(Loc.T("tray.settings"), () => { ShowMain(); main?.OpenSettings(); });
        Item(Loc.T("common.openFolder"), () => OpenFolder(S.OutputDir));
        m.Items.Add(new Separator());
        // Creaps Hub: open it, or (not installed yet) show the Creaps row in Settings with its "Install" button
        Item("Creaps Hub", () => { if (HubLink.Installed) HubLink.OpenOrInstall(); else { ShowMain(); main?.ShowCreaps(); } });
        Item(Loc.T("tray.quit"), Quit);
        Native.SetForegroundWindow(tray.Handle);
        m.Placement = PlacementMode.MousePoint;
        m.Closed += (_, _) => ScheduleTrim();
        m.IsOpen = true;
    }

    public static void OpenFolder(string dir)
    {
        try { Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo("explorer.exe", Ff.Q(dir)) { UseShellExecute = true }); } catch { }
    }

    public static void ShowInFolder(string file)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", "/select," + Ff.Q(file)) { UseShellExecute = true }); } catch { }
    }

    // ---------- Recording ----------
    CaptureTarget ResolveTarget(SourceKind? forced, CaptureTarget explicitTarget)
    {
        if (explicitTarget != null) return explicitTarget;
        var src = forced?.ToString().ToLowerInvariant() ?? S.Source;
        switch (src)
        {
            case "audio": return new CaptureTarget { Kind = SourceKind.Audio };
            case "all": return new CaptureTarget { Kind = SourceKind.All };
            case "region": return null; // the area must be confirmed first, also one left from before
            case "window":
                // Via shortcut: the foreground window; if it is ours, the last chosen window
                var fg = GetForegroundWindow();
                var wins = Native.ListWindows();
                var w = wins.FirstOrDefault(x => x.Hwnd == fg) ?? wins.FirstOrDefault(x => x.Hwnd == SelectedWindow);
                if (w == null) throw new Exception(Loc.T("err.noWindow"));
                return new CaptureTarget { Kind = SourceKind.Window, Hwnd = w.Hwnd, Title = w.Title };
            default:
                var mons = Native.ListMonitors();
                var mon = mons.FirstOrDefault(x => x.Device == S.ScreenDevice) ?? mons.FirstOrDefault(x => x.Primary) ?? mons.First();
                return new CaptureTarget { Kind = SourceKind.Screen, Monitor = mon };
        }
    }

    /// <summary>
    /// Screenshot: freezes all screens, lets the user select an area on them and opens it in the editor
    /// (drawing, arrows, shapes, text… then copy / save).
    /// </summary>
    public async Task TakeScreenshot()
    {
        if (Busy || picking || Session != null || annotators.Count > 0) return;
        ShotToast.CloseAll(); // never capture our own notification
        Busy = true; LastMessage = null;
        try
        {
            // Capture the moment the key was pressed: image first, everything else after. No window is hidden or raised,
            // so open menus, Explorer etc. stay as they are. Our own windows are excluded from capture.
            var sw = Stopwatch.StartNew();
            // If the main window is open, exclude it from capture only for this moment (if it were always excluded it would
            // also be invisible in screen sharing such as Bridge), take the image, then include it again.
            IntPtr mh = main != null && main.IsVisible ? new System.Windows.Interop.WindowInteropHelper(main).Handle : IntPtr.Zero;
            if (mh != IntPtr.Zero && Native.SetWindowDisplayAffinity(mh, 0x11)) Native.DwmFlush(); else mh = IntPtr.Zero;
            System.Windows.Media.Imaging.BitmapSource frozen;
            try
            {
                frozen = Native.CaptureVirtualScreen();
                // HDR monitors: GDI clips the HDR desktop; replace them with the GPU-converted image (like the screen)
                frozen = HdrCapture.FixHdrMonitors(frozen);
            }
            finally { if (mh != IntPtr.Zero) Native.Include(mh); }
            Log.Write($"Screen frozen: {frozen.PixelWidth}x{frozen.PixelHeight} ({sw.ElapsedMilliseconds} ms)");
            // Image taken; close the Start menu etc. if open so the editor does not end up behind it
            if (Native.DismissShellPopups()) { Log.Write("Shell popup closed (Start/search/notifications)."); await Task.Delay(250); }
            OpenAnnotator(frozen);
        }
        catch (Exception ex)
        {
            Log.Write("Screenshot error: " + ex);
            LastMessage = ex.Message;
            Dialog.Show(null, Loc.T("err.shotFailed"), ex.Message);
        }
        finally
        {
            Busy = false; StateChanged?.Invoke();
            ScheduleTrim();
        }
        await Task.CompletedTask;
    }
    public static System.Windows.Media.Imaging.BitmapSource LoadBitmap(string path)
    {
        var img = new System.Windows.Media.Imaging.BitmapImage();
        img.BeginInit(); img.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        img.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile;
        img.UriSource = new Uri(path); img.EndInit(); img.Freeze();
        return img;
    }

    /// <summary>Tray balloon (to inform the user after a window closed).</summary>
    public void Notify(string title, string text, bool error = false) { try { ShotToast.Message(title, text, error); } catch (Exception ex) { Log.Write("Notification: " + ex.Message); } }

    void OpenAnnotator(System.Windows.Media.Imaging.BitmapSource bmp)
    {
        var aw = new AnnotateWindow(bmp);
        annotators.Add(aw);
        aw.Closed += (_, _) => { annotators.Remove(aw); ScheduleTrim(); };
        aw.Show();
        Native.ForceForeground(aw);
        // If a shell popup just closed, focus may return to the old app a moment later: take it once more
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        t.Tick += (_, _) => { t.Stop(); if (aw.IsVisible && !aw.IsActive) Native.ForceForeground(aw); };
        t.Start();
    }

    public static CaptureTarget RegionTarget(Native.RECT r)
    {
        // If one screen fully contains the area, GPU capture (ddagrab) can be used
        var mon = Native.ListMonitors().FirstOrDefault(m => r.Left >= m.Bounds.Left && r.Top >= m.Bounds.Top && r.Right <= m.Bounds.Right && r.Bottom <= m.Bounds.Bottom);
        return new CaptureTarget { Kind = SourceKind.Region, Region = r, Monitor = mon, Title = Loc.F("src.regionSize", r.W, r.H) };
    }

    public Native.RECT? SavedRegion => S.RegionW > 0
        ? new Native.RECT { Left = S.RegionX, Top = S.RegionY, Right = S.RegionX + S.RegionW, Bottom = S.RegionY + S.RegionH }
        : null;

    /// <summary>
    /// Opens the area selector and stores the chosen area. The main window is hidden meanwhile.
    /// record: the recording starts as soon as the area is confirmed (Start button, Enter or the recording shortcut).
    /// </summary>
    public async Task<bool> PickRegion(bool record = false)
    {
        if (picking) return false;
        picking = true;
        try
        {
            bool hadMain = main != null && main.IsVisible;
            if (hadMain) main.Hide();
            await Task.Delay(150);
            var r = await RegionSelector.Pick(SavedRegion, record, S.HotkeyToggle, w => { if (record) waiting = w; });
            if (r is { } v) { S.RegionX = v.Left; S.RegionY = v.Top; S.RegionW = v.W; S.RegionH = v.H; S.Save(); }
            if (hadMain && main != null && !(record && r != null)) { main.Show(); if (!Offscreen) Native.ForceForeground(main); }
            StateChanged?.Invoke();
            return r != null;
        }
        finally { waiting = null; picking = false; }
    }

    static Native.RECT CountdownArea(CaptureTarget t)
    {
        switch (t.Kind)
        {
            case SourceKind.Screen when t.Monitor != null: return t.Monitor.Bounds;
            case SourceKind.Region: return Native.MonitorAt(t.Region.Left + t.Region.W / 2, t.Region.Top + t.Region.H / 2).Bounds;
            case SourceKind.Window when Native.GetWindowRect(t.Hwnd, out var wr): return Native.MonitorAt(wr.Left + wr.W / 2, wr.Top + wr.H / 2).Bounds;
            default: return Native.MonitorUnderCursor().Bounds;
        }
    }

    public async Task StartRecording(SourceKind? forced, CaptureTarget explicitTarget)
    {
        if (Busy || picking || Session != null) return;
        Busy = true; LastMessage = null; StateChanged?.Invoke();
        ShotToast.CloseAll(); // keep notifications out of the recording
        RecordingSession sess = null;
        try
        {
            // If ffmpeg is missing, download it first (with a progress window); if that fails, recording does not start
            if (!Ff.Available && !await FfmpegSetup.EnsureWithUiAsync(main)) { LastMessage = Loc.F("ffmpeg.failShort", FfmpegSetup.LastError); return; }
            var target = ResolveTarget(forced, explicitTarget);
            if (target == null)
            {
                // Area: show the one from before (or let the user draw one) and wait for the OK
                if (!await PickRegion(record: true)) return;
                target = RegionTarget(SavedRegion.Value);
            }
            // Keep the main window out of the recording and free its memory
            main?.Close();
            if (S.CountdownOn)
            {
                bool go = await CountdownWindow.Run(3, CountdownArea(target), w => countdown = w);
                countdown = null;
                if (!go) { LastMessage = Loc.T("main.countdownCancelled"); return; }
            }
            sess = new RecordingSession(S, target);
            await sess.StartAsync();
            Session = sess;
            // The choice was for this recording; the next one starts from the standard source again
            if (!S.RememberChoices && forced == null) { S.ForgetSource(); S.Save(); }
            if (!string.IsNullOrEmpty(sess.Warning)) Notify(Loc.T("toast.warnTitle"), sess.Warning.Trim(), true);
            if (S.ShowIndicator)
            {
                pill = new PillWindow(sess, target);
                pill.Show();
            }
            if (target.Kind == SourceKind.Region)
            {
                frame = new RegionFrame(target.Region);
                frame.Show();
            }
            tray?.SetRecording(true, Loc.T("tray.recording"));
            tick.Start();
        }
        catch (Exception ex)
        {
            Log.Write("Could not start: " + ex);
            LastMessage = ex.Message;
            if (sess != null && Session == null) try { Directory.Delete(sess.Take.Dir, true); } catch { }
            Dialog.Show(null, Loc.T("err.startFailed"), ex.Message);
        }
        finally { Busy = false; StateChanged?.Invoke(); }
    }

    void OnTick()
    {
        if (Session == null) { tick.Stop(); return; }
        tray?.SetTip(Loc.F("tray.recordingTip", Session.Elapsed.ToString(@"hh\:mm\:ss"), string.IsNullOrEmpty(S.HotkeyToggle) ? "" : " / " + S.HotkeyToggle));
        pill?.UpdateTime();
    }

    public async Task StopRecording()
    {
        if (Busy || Session == null) return;
        Busy = true; StateChanged?.Invoke();
        tick.Stop();
        var sess = Session;
        pill?.SetBusy();
        try
        {
            var take = await sess.StopAsync();
            Session = null;
            pill?.Close(); pill = null;
            frame?.Close(); frame = null;
            tray.SetRecording(false, IdleTip());
            var rv = new ReviewWindow(take);
            reviews.Add(rv);
            rv.Closed += (_, _) => { reviews.Remove(rv); ScheduleTrim(); };
            rv.Show();
            rv.Activate();
        }
        catch (Exception ex)
        {
            Log.Write("Stop error: " + ex);
            Session = null;
            pill?.Close(); pill = null;
            frame?.Close(); frame = null;
            tray.SetRecording(false, IdleTip());
            Dialog.Show(null, Loc.T("err.stopFailed"), ex.Message);
        }
        finally { Busy = false; StateChanged?.Invoke(); }
    }

    public async Task AbortRecording()
    {
        if (Busy || Session == null) return;
        Busy = true;
        tick.Stop();
        try { await Session.AbortAsync(); } catch { }
        Session = null;
        pill?.Close(); pill = null;
        frame?.Close(); frame = null;
        tray?.SetRecording(false, IdleTip());
        Busy = false; StateChanged?.Invoke();
        ScheduleTrim();
    }

    public async void Quit()
    {
        if (Session != null) await AbortRecording();
        foreach (var r in reviews.ToList()) r.Close();
        foreach (var a in annotators.ToList()) a.Close();
        if (reviews.Count > 0 || annotators.Count > 0) return; // the user cancelled closing
        tray?.Dispose();
        Shutdown();
    }

    bool ownsInstance; // this process is the running Capture (not a --quit / --toggle helper)

    protected override void OnExit(ExitEventArgs e)
    {
        keyHook?.Dispose(); keyHook = null;
        tray?.Dispose(); tray = null;
        // Every window is closed now: remove this session's temporary recording parts (a review window deletes its own
        // in the background, which may not finish before the process ends)
        if (ownsInstance && Session == null) TakeFiles.DeleteAllTakes();
        base.OnExit(e);
    }
}
