using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Path = System.IO.Path;

namespace Capture;

/// <summary>The small main window: what to record, sound, picture, start; and the settings.</summary>
public sealed class MainWindow : Window
{
    sealed record Choice(string Id, string Name) { public override string ToString() => Name; }

    readonly App app = App.Me;
    Settings S => app.S;
    bool loading = true;

    readonly ToggleButton tabRec, tabSet, pin;
    readonly StackPanel pageRec = new(), pageSet = new() { IsVisible = false };
    readonly ScrollViewer scroller = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly Dictionary<string, ToggleButton> cards = new();
    readonly ComboBox screens = new(), windows = new(), mics = new();
    readonly Control screenRow, windowRow, regionRow, videoOpts;
    readonly TextBlock regionText = Ui.Text("", 13), windowHint, status = Ui.Text("", 12, "TextDim", wrap: true), recText = new() { VerticalAlignment = VerticalAlignment.Center }, recKey = new() { FontSize = 13, FontWeight = FontWeight.SemiBold, Opacity = 0.95, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
    readonly Border recDot = new() { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Background = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
    readonly Border screenNote, lostNote, micNote;
    readonly ToggleSwitch micOn, sysOn;
    readonly Button recBtn, shotBtn;
    ToggleButton fps30, fps60; ToggleSwitch topmost, remember;
    TextBlock hkInfo;

    public MainWindow()
    {
        Title = "Capture"; Width = 480; Height = 560; CanResize = false; CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        tabRec = Tab("main.tabRecord", () => ShowTab(false)); tabSet = Tab("main.tabSettings", () => ShowTab(true)); tabRec.IsChecked = true;
        pin = new ToggleButton { Classes = { "pin" }, Content = Ui.Icon("\uE718", 18), IsChecked = S.AlwaysOnTop };
        ToolTip.SetTip(pin, Loc.T("main.pinTip")); pin.IsCheckedChanged += (_, _) => SetTopmost(pin.IsChecked == true);

        // ---- record page
        var source = new UniformGrid { Columns = 5, Margin = new Thickness(-3, 0) };
        foreach (var (id, icon, text, tip) in new[] { ("all", "\uE740", "src.allShort", null), ("screen", "\uE7F4", "src.screen", null), ("window", "\uE923", "src.window", null), ("region", "\uE7A8", "src.region", "src.regionTip"), ("audio", "\uE8D6", "src.audioShort", null) })
        {
            var label = new TextBlock { Text = Loc.T(text), HorizontalAlignment = HorizontalAlignment.Center };
            var c = new ToggleButton { Classes = { "card" }, Content = Ui.Col(6, Ui.Icon(icon, 20), label) };
            if (tip != null) ToolTip.SetTip(c, Loc.T(tip));
            c.Click += async (_, _) => { SetSource(id, true); if (id == "region") await PickRegion(); };   // also when it is already chosen
            cards[id] = c; source.Children.Add(c);
        }
        screenRow = screens; screens.Margin = new Thickness(0, 8, 0, 0);
        screens.SelectionChanged += (_, _) => { if (!loading && screens.SelectedItem is MacDisplay d) { S.ScreenDevice = d.Id.ToString(); S.Save(); } };
        var refresh = Ui.Button("\uE72C", null, () => _ = LoadWindows(), "icon", Loc.T("main.refreshWindows")); refresh.Height = 30; refresh.Width = 32; refresh.Margin = new Thickness(6, 0, 0, 0);
        windowRow = Ui.Grid("*,Auto", "Auto", (windows, 0, 0), (refresh, 1, 0)); windowRow.Margin = new Thickness(0, 8, 0, 0);
        windows.SelectionChanged += (_, _) => { if (windows.SelectedItem is MacWindow w) app.SelectedWindow = w.Id; };
        var region = new Border { Background = Ui.Res("Bg2"), BorderBrush = Ui.Res("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Height = 30, Padding = new Thickness(10, 0), Margin = new Thickness(0, 8, 0, 0), Child = Ui.Grid("*,Auto", "*", (regionText, 0, 0), (Ui.Icon("\uE70F", 13, "TextDim"), 1, 0)) };
        ToolTip.SetTip(region, Loc.T("main.regionChangeTip")); region.PointerReleased += async (_, _) => await PickRegion(); regionRow = region;
        windowHint = Ui.Text(Loc.T("main.windowHint"), 12, "TextFaint", margin: new Thickness(2, 6, 0, 0), wrap: true);

        // the first time macOS asks itself; its question stays open, so System Settings must not come on top of it
        screenNote = Note(Loc.T("mac.access.screenTitle"), Loc.T("mac.access.screenText"), (Loc.T("mac.access.open"), () => { if (S.ScreenAsked) Permissions.OpenScreenSettings(); else { S.ScreenAsked = true; S.Save(); _ = Permissions.AskScreen(); } }));
        lostNote = Note(Loc.T("mac.access.lostTitle"), Loc.T("mac.access.lostText"), (Loc.T("mac.access.renew"), () => _ = Permissions.Renew()), (Loc.T("mac.access.open"), Permissions.OpenScreenSettings));
        micNote = Note(null, Loc.T("mac.access.micText"), (Loc.T("mac.access.open"), Permissions.OpenMicSettings));
        micOn = Switch(S.Mic, v => { S.Mic = v; S.Save(); mics.IsEnabled = v; Refresh(); if (v && Permissions.Mic == Access.Ask) _ = Permissions.AskMic(); });
        sysOn = Switch(S.SysAudio, v => { S.SysAudio = v; S.Save(); });
        mics.Margin = new Thickness(0, 8, 0, 0); mics.IsEnabled = S.Mic;
        mics.SelectionChanged += (_, _) => { if (!loading && mics.SelectedItem is Choice c) { S.MicDevice = c.Id; S.Save(); } };
        var sound = Ui.Card(Ui.Col(0, Line(Ui.Icon("\uE720", 17, "TextDim"), Loc.T("main.mic"), micOn), mics, micNote, new Border { Height = 1, Background = Ui.Res("Line"), Margin = new Thickness(0, 12) }, Line(Ui.Icon("\uE767", 17, "TextDim"), Loc.T("main.sys"), sysOn)), new Thickness(14, 8));

        fps30 = new ToggleButton { Classes = { "chip" }, Content = "30" }; fps60 = new ToggleButton { Classes = { "chip" }, Content = "60" };
        foreach (var (b, n) in new[] { (fps30, 30), (fps60, 60) }) b.Click += (_, _) => { S.Fps = n; S.Save(); fps30.IsChecked = n == 30; fps60.IsChecked = n == 60; };
        fps30.IsChecked = S.Fps != 60; fps60.IsChecked = S.Fps == 60;
        var cursor = Switch(S.DrawMouse, v => { S.DrawMouse = v; S.Save(); });
        videoOpts = Ui.Col(0, Head("main.video"), Ui.Card(Ui.Grid("Auto,Auto,*,Auto,Auto", "Auto", (Ui.Text(Loc.T("main.fps"), 13, "TextDim", margin: new Thickness(0, 0, 10, 0)), 0, 0), (Ui.Row(0, fps30, fps60), 1, 0), (Ui.Text(Loc.T("main.cursor"), 13, "TextDim", margin: new Thickness(0, 0, 10, 0)), 3, 0), (cursor, 4, 0)), new Thickness(14, 8)));

        recBtn = Ui.Button(null, "", Record, "record"); recText.Text = Loc.T("main.start");
        var recMiddle = Ui.Row(10, recDot, recText); recMiddle.HorizontalAlignment = HorizontalAlignment.Center;
        recBtn.Content = new Panel { Children = { recMiddle, recKey } }; recBtn.Padding = new Thickness(14, 0);
        shotBtn = Ui.Button("\uE722", null, Shoot, "shot"); ((GlyphIcon)shotBtn.Content).Size = 22; shotBtn.Margin = new Thickness(8, 0, 0, 0);
        var go = Ui.Grid("*,Auto", "Auto", (recBtn, 0, 0), (shotBtn, 1, 0)); go.Margin = new Thickness(0, 14, 0, 0);
        status.Margin = new Thickness(2, 10, 0, 0);
        pageRec.Children.AddRange([screenNote, lostNote, Head("main.source"), source, screenRow, windowRow, regionRow, windowHint, Head("main.audio"), sound, videoOpts, go, status]);

        BuildSettings();

        // ---- frame
        var tabs = new Border { Background = Ui.Res("Bg2"), CornerRadius = new CornerRadius(9), Padding = new Thickness(2), Height = 38, Child = Ui.Row(0, tabRec, tabSet) };
        var brand = TitleBar.Brand("Capture");
        var bar = Ui.Grid("*,Auto", "52", (brand, 0, 0), (Ui.Row(6, tabs, pin), 1, 0));
        bar.Background = Brushes.Transparent; bar.Margin = new Thickness(0, 0, 12, 0);
        TitleBar.Attach(this, brand);
        bar.PointerPressed += (_, e) => { if (e.GetCurrentPoint(bar).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        scroller.Content = new Panel { Margin = new Thickness(16, 0, 16, 14), Children = { pageRec, pageSet } };
        Content = Ui.Grid("*", "52,*", (bar, 0, 0), (scroller, 0, 1));

        Topmost = S.AlwaysOnTop;
        LoadScreens(); _ = LoadMics();
        SetSource(cards.ContainsKey(S.Source) ? S.Source : "screen", false);
        loading = false;
        app.StateChanged += Refresh; Permissions.Changed += Refresh;
        Closed += (_, _) => { app.StateChanged -= Refresh; Permissions.Changed -= Refresh; };
        // back from System Settings: look at the permissions again
        Activated += (_, _) => { if (Permissions.Known && (!Permissions.Screen || Permissions.Mic == Access.Denied)) _ = Permissions.Check(); };
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        Refresh();
    }

    // ---------- pieces ----------

    static ToggleButton Tab(string text, Action a) { var b = new ToggleButton { Classes = { "tab" }, Content = Loc.T(text), }; b.Click += (_, _) => a(); return b; }
    static TextBlock Head(string key) => Ui.Text(Loc.T(key), 12, "TextFaint", FontWeight.SemiBold, new Thickness(2, 14, 0, 6));

    static ToggleSwitch Switch(bool on, Action<bool> set)
    {
        var s = new ToggleSwitch { IsChecked = on, OnContent = null, OffContent = null, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, -12, 0) };   // the empty place of the text
        s.IsCheckedChanged += (_, _) => set(s.IsChecked == true);
        return s;
    }

    static Grid Line(Control icon, string text, Control right)
    {
        var t = Ui.Text(text, 13, wrap: true);
        return icon == null ? Ui.Grid("*,Auto", "Auto", (t, 0, 0), (right, 1, 0)) : Ui.Grid("Auto,*,Auto", "Auto", (icon, 0, 0), (With(t, new Thickness(10, 0, 0, 0)), 1, 0), (right, 2, 0));
    }
    static T With<T>(T c, Thickness margin) where T : Control { c.Margin = margin; return c; }

    /// <summary>A missing permission: what it is for, and the button that leads to System Settings.</summary>
    static Border Note(string title, string text, params (string label, Action act)[] buttons)
    {
        var body = Ui.Col(6);
        if (title != null) body.Children.Add(Ui.Text(title, 13, "Io", FontWeight.SemiBold, wrap: true));
        body.Children.Add(Ui.Text(text, 12, "TextDim", wrap: true));
        var row = Ui.Row(8); body.Children.Add(row);
        foreach (var (label, act) in buttons) { var b = Ui.Button(buttons.Length == 1 ? "\uE8E5" : null, label, act); b.Height = 30; row.Children.Add(b); }
        return new Border { Background = Ui.Res("Bg1"), BorderBrush = Ui.Res("Io"), BorderThickness = new Thickness(title == null ? 0 : 1), CornerRadius = new CornerRadius(10), Padding = title == null ? new Thickness(0, 8, 0, 0) : new Thickness(14, 12), Margin = new Thickness(0, title == null ? 0 : 6, 0, 0), Child = body, IsVisible = false };
    }

    // ---------- record page ----------

    void LoadScreens()
    {
        var all = MacNative.Displays();
        screens.ItemsSource = all; screens.SelectedItem = all.FirstOrDefault(d => d.Id.ToString() == S.ScreenDevice) ?? all[0];
    }

    async Task LoadMics()
    {
        var list = new List<Choice> { new("", Loc.T("main.defaultMic")) };
        mics.ItemsSource = list; mics.SelectedIndex = 0;
        try { list = [.. list, .. (await RecordingSession.Microphones()).Select(m => new Choice(m.id, m.name))]; } catch (EngineException e) { Log.Write("Microphones: " + e.Message); return; }
        bool l = loading; loading = true;
        mics.ItemsSource = list; mics.SelectedItem = list.FirstOrDefault(m => m.Id == S.MicDevice) ?? list[0];
        loading = l;
    }

    async Task LoadWindows()
    {
        try
        {
            var list = await RecordingSession.Windows();
            uint before = app.SelectedWindow;
            windows.ItemsSource = list; windows.SelectedItem = list.FirstOrDefault(w => w.Id == before) ?? list.FirstOrDefault();
        }
        catch (EngineException e) { Log.Write("Windows: " + e.Message); windows.ItemsSource = null; if (e.Code == "noScreenPermission") _ = Permissions.Check(); }
    }

    void SetSource(string id, bool user)
    {
        foreach (var (key, c) in cards) c.IsChecked = key == id;
        screenRow.IsVisible = id == "screen"; windowRow.IsVisible = windowHint.IsVisible = id == "window"; regionRow.IsVisible = id == "region"; videoOpts.IsVisible = id != "audio";
        if (id == "window") _ = LoadWindows();
        if (user) { S.Source = id; S.Save(); }
        Fit();
    }

    async Task PickRegion() { if (!app.Busy && app.Session == null) await app.PickRegion(); }

    void Refresh()
    {
        bool rec = app.Session != null;
        recText.Text = Loc.T(app.Busy ? "main.preparing" : rec ? "main.stop" : "main.start");
        recDot.CornerRadius = new CornerRadius(rec ? 2 : 6);
        recBtn.IsEnabled = !app.Busy; shotBtn.IsEnabled = !app.Busy && !rec;
        ToolTip.SetTip(shotBtn, Loc.T("main.shotTip") + (string.IsNullOrEmpty(S.HotkeyShot) ? "" : "  ·  " + Hotkey.Show(S.HotkeyShot)));
        recKey.Text = Hotkey.Show(S.HotkeyToggle);
        if (Permissions.Screen && app.LastMessage == Loc.T("mac.err.noScreenPermission")) app.LastMessage = null;   // it was turned on meanwhile
        if (app.SavedRegion is { } r) { double k = MacNative.DisplayAt(r.Center).Scale; regionText.Text = Loc.F("main.regionInfo", Math.Round(r.Width * k), Math.Round(r.Height * k), r.X, r.Y); }
        else regionText.Text = Loc.T("main.regionNone");
        if (cards.TryGetValue(S.Source, out var card) && card.IsChecked != true) SetSource(S.Source, false);   // back to "Screen" once a recording has started
        regionText.Foreground = Ui.Res(app.SavedRegion != null ? "Text" : "TextDim");
        screenNote.IsVisible = Permissions.Known && !Permissions.Screen && !Permissions.Lost;
        lostNote.IsVisible = Permissions.Known && !Permissions.Screen && Permissions.Lost;
        // about the permission: the note above says the same and more, and once it is there again the message is old
        status.Text = app.LastMessage ?? "";
        bool aboutAccess = status.Text == Loc.T("mac.err.noScreenPermission") || status.Text == Loc.T("mac.access.lostTitle");
        status.IsVisible = status.Text.Length > 0 && !(aboutAccess && (Permissions.Screen || screenNote.IsVisible || lostNote.IsVisible));
        micNote.IsVisible = Permissions.Known && S.Mic && Permissions.Mic == Access.Denied;
        Fit();
    }

    async void Record()
    {
        if (app.Session != null) { await app.StopRecording(); return; }
        CaptureTarget t = null;
        if (S.Source == "window" && Permissions.Screen)
        {
            if (windows.SelectedItem is not MacWindow w) { app.LastMessage = Loc.T("main.pickWindowFirst"); Refresh(); return; }
            t = App.WindowTarget(w);
        }
        // the area is written right above this button: start with it (the shortcut and the menu show it first and wait for the OK)
        else if (S.Source == "region" && app.SavedRegion is { } r) t = App.RegionTarget(r);
        await app.StartRecording(null, t);
    }

    async void Shoot() => await app.TakeScreenshot();

    // ---------- settings page ----------

    void BuildSettings()
    {
        var keys = new Grid { ColumnDefinitions = new ColumnDefinitions("*,140"), RowSpacing = 8 };
        foreach (var (text, get, set) in new (string, Func<string>, Action<string>)[]
        {
            ("main.hkToggle", () => S.HotkeyToggle, v => S.HotkeyToggle = v), ("main.hkAudio", () => S.HotkeyAudio, v => S.HotkeyAudio = v),
            ("main.hkShow", () => S.HotkeyShow, v => S.HotkeyShow = v), ("main.hkShot", () => S.HotkeyShot, v => S.HotkeyShot = v),
        })
        {
            int row = keys.RowDefinitions.Count; keys.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = Ui.Text(Loc.T(text), 13, "TextDim", margin: new Thickness(0, 0, 8, 0), wrap: true); var box = KeyBox(get, set);
            Grid.SetRow(label, row); Grid.SetRow(box, row); Grid.SetColumn(box, 1); keys.Children.Add(label); keys.Children.Add(box);
        }
        hkInfo = Ui.Text("", 12, "TextFaint", margin: new Thickness(0, 10, 0, 0), wrap: true);

        topmost = Switch(S.AlwaysOnTop, SetTopmost);
        ToggleSwitch login = null; bool undo = false;
        login = Switch(LoginItem.On, v => { if (undo || LoginItem.Set(v)) return; undo = true; login.IsChecked = !v; undo = false; });
        var lang = new ComboBox { ItemsSource = new[] { new Choice("en", Loc.LanguageName("en")), new Choice("tr", Loc.LanguageName("tr")) } }; lang.SelectedIndex = Loc.Lang == "tr" ? 1 : 0;
        lang.SelectionChanged += (_, _) => { if (lang.SelectedItem is Choice c && c.Id != Loc.Lang) Dispatcher.UIThread.Post(() => app.ChangeLanguage(c.Id)); };
        var enc = new ComboBox { ItemsSource = new[] { new Choice("auto", Loc.T("mac.encAuto")), new Choice("x264", Loc.T("main.encCpu")) } }; enc.SelectedIndex = S.Encoder == "x264" ? 1 : 0; ToolTip.SetTip(enc, Loc.T("mac.encTip"));
        enc.SelectionChanged += (_, _) => { if (enc.SelectedItem is Choice c) { S.Encoder = c.Id; S.Save(); } };
        foreach (var c in new[] { lang, enc }) c.Width = 180;
        var general = Ui.Col(4, Line(null, Loc.T("main.autoStart"), login), Line(null, Loc.T("main.indicator"), Switch(S.ShowIndicator, v => { S.ShowIndicator = v; S.Save(); })),
            Line(null, Loc.T("main.notifications"), Switch(S.Notifications, v => { S.Notifications = v; S.Save(); if (!v) ShotToast.CloseAll(); })), Line(null, Loc.T("main.countdown"), Switch(S.CountdownOn, v => { S.CountdownOn = v; S.Save(); })),
            Ui.Tip(Line(null, Loc.T("main.remember"), remember = Switch(S.RememberChoices, v => { S.RememberChoices = v; if (!v) S.ForgetChoices(); S.Save(); Refresh(); })), Loc.T("main.rememberTip")),
            Line(null, Loc.T("main.topmost"), topmost), Line(null, Loc.T("main.language"), lang), Line(null, Loc.T("mac.encoder"), enc));

        var dir = new TextBox { IsReadOnly = true, Text = Ui.Home(S.OutputDir) }; ToolTip.SetTip(dir, S.OutputDir);
        var pick = Ui.Button(null, Loc.T("main.pick"), async () =>
        {
            var at = System.IO.Directory.Exists(S.OutputDir) ? await StorageProvider.TryGetFolderFromPathAsync(S.OutputDir) : null;
            var f = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Loc.T("main.folderPick"), SuggestedStartLocation = at });
            if (f.Count > 0 && f[0].TryGetLocalPath() is { } p) { S.OutputDir = p; dir.Text = Ui.Home(p); ToolTip.SetTip(dir, p); S.Save(); }
        });
        pick.Height = 30; pick.Margin = new Thickness(6, 0, 4, 0);
        var folder = Ui.Grid("*,Auto,Auto", "Auto", (dir, 0, 0), (pick, 1, 0), (Ui.Button("\uED25", null, () => Files.OpenFolder(S.OutputDir), "icon", Loc.T("common.openFolder")), 2, 0));

        var updState = Ui.Text(MacUpdate.CanUpdate ? "" : Loc.T("mac.update.notInstalled"), 12, "TextFaint", wrap: true); updState.IsVisible = updState.Text.Length > 0;
        var check = Ui.Button(null, Loc.T("main.checkUpdates"), null); check.Height = 30; check.IsVisible = MacUpdate.CanUpdate;
        check.Click += async (_, _) => { check.IsEnabled = false; updState.IsVisible = true; updState.Text = Loc.T("update.checking"); Fit(); updState.Text = await MacUpdate.CheckNow(); check.IsEnabled = true; };
        var updates = Ui.Col(8, Ui.Grid("*,Auto", "Auto", (Ui.Col(2, Ui.Text(Loc.F("main.version", MacUpdate.Version), 13), updState), 0, 0), (check, 1, 0)), Line(null, Loc.T("main.autoUpdate"), Switch(S.CheckForUpdatesAutomatically, v => { S.CheckForUpdatesAutomatically = v; S.Save(); })));

        var feedback = Ui.Button("\uE715", Loc.T("creaps.feedback"), Feedback, tip: Loc.T("creaps.feedbackTip")); feedback.Height = 30;
        var creaps = Ui.Row(8, feedback);
        if (Files.HubInstalled) { var hub = Ui.Button("\uE71D", Loc.T("creaps.hubOpen"), Files.OpenHub, tip: Loc.T("creaps.hubAbout")); hub.Height = 30; creaps.Children.Insert(0, hub); }
        var quit = Ui.Button(null, Loc.T("main.quit"), app.Quit, "ghost"); quit.Height = 30;
        var foot = Ui.Grid("*,Auto", "Auto", (Ui.Text(Loc.T("main.trayNote"), 12, "TextFaint", wrap: true), 0, 0), (quit, 1, 0)); foot.Margin = new Thickness(2, 12, 0, 0);
        Border Card(Control c) => Ui.Card(c, new Thickness(14, 12));
        pageSet.Children.AddRange([Head("main.hotkeys"), Card(Ui.Col(0, keys, hkInfo)), Head("main.general"), Card(general), Head("main.folder"), Card(folder), Head("main.updates"), Card(updates), Ui.Text("CREAPS", 12, "TextFaint", FontWeight.SemiBold, new Thickness(2, 14, 0, 6)), Card(creaps), foot]);
        ShowHotkeyErrors();
    }

    /// <summary>A box that takes the next key combination.</summary>
    Control KeyBox(Func<string> get, Action<string> set)
    {
        var text = new TextBlock { Text = Hotkey.Show(get()), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
        var box = new Border { Height = 30, Background = Ui.Res("Bg2"), BorderBrush = Ui.Res("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Focusable = true, Child = text };
        box.PointerPressed += (_, e) => { box.Focus(); e.Handled = true; };
        box.GotFocus += (_, _) => { Hotkey.Clear(); box.BorderBrush = Ui.Res("Accent"); text.Text = Loc.T("main.hkPress"); text.FontSize = 12; Info(Loc.T("main.hkCapturing"), "TextFaint"); };
        box.LostFocus += (_, _) => { box.BorderBrush = Ui.Res("Line"); text.Text = Hotkey.Show(get()); text.FontSize = 13; app.RegisterHotkeys(); ShowHotkeyErrors(); Refresh(); };
        box.KeyDown += (_, e) =>
        {
            e.Handled = true;
            if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) { Focus(); return; }
            string val;
            if (e.Key is Key.Back or Key.Delete && e.KeyModifiers == KeyModifiers.None) val = "";
            else
            {
                val = Hotkey.From(e.KeyModifiers, e.Key, e.PhysicalKey);
                if (val == null) return;   // a modifier alone
                // Option or Shift alone types characters on a Mac
                if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0 && !Hotkey.IsFunctionKey(e.PhysicalKey)) { Info(Loc.T("main.hkNeedMod"), "Io"); return; }
            }
            set(val); S.Save(); Focus();
        };
        return box;
    }

    void Info(string text, string color) { hkInfo.Text = text; hkInfo.Foreground = Ui.Res(color); }
    void ShowHotkeyErrors() { bool ok = app.HotkeyErrors.Count == 0; Info(ok ? Loc.T("main.hkInfo") : Loc.F("main.hkFailed", string.Join(", ", app.HotkeyErrors)), ok ? "TextFaint" : "Io"); }

    void SetTopmost(bool on) { if (S.AlwaysOnTop != on) { S.AlwaysOnTop = on; S.Save(); } Topmost = on; pin.IsChecked = on; if (topmost != null) topmost.IsChecked = on; }

    static void Feedback()
    {
        var subject = Loc.F("mac.feedback.subject", MacUpdate.Version);
        var body = Loc.F("mac.feedback.body", MacUpdate.Version, MacNative.SystemVersion, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture);
        Files.OpenUrl("mailto:creapsgame@gmail.com?subject=" + Uri.EscapeDataString(subject) + "&body=" + Uri.EscapeDataString(body));
    }

    // ---------- window ----------

    void ShowTab(bool settings) { tabRec.IsChecked = !settings; tabSet.IsChecked = settings; pageRec.IsVisible = !settings; pageSet.IsVisible = settings; scroller.Offset = default; Fit(); }
    public void OpenSettings() => ShowTab(true);

    /// <summary>As high as its content, but never lower than the Dock: then the page scrolls.</summary>
    void Fit()
    {
        if (scroller.Content is not Control c) return;
        // a change deep inside is only passed up by the next layout run: measure everything afresh
        foreach (var x in c.GetVisualDescendants().OfType<Layoutable>()) x.InvalidateMeasure();
        c.InvalidateMeasure(); c.Measure(new Size(Width, double.PositiveInfinity));
        var d = MacNative.DisplayAt(new Point(Position.X + Width / 2, Position.Y + 20));
        Height = Math.Clamp(Math.Ceiling(c.DesiredSize.Height) + TitleBar.Height, 200, Math.Max(300, MacNative.WorkingArea(this, d).Bottom - Position.Y - 12));
    }

    /// <summary>Below the menu bar at the right, near Capture's icon, on the display with the mouse.</summary>
    public void PlaceTopRight()
    {
        var b = MacNative.DisplayUnderMouse().Bounds;
        Position = new PixelPoint((int)(b.Right - Width - 16), (int)(b.Y + 44));
        Fit();
    }

    void OnKey(object s, KeyEventArgs e)
    {
        if (e.Source is Border { Focusable: true } || TitleBar.ListOpen(this)) return;   // a shortcut box or an open list takes the keys
        if (e.Key == Key.Escape || Ui.Cmd(e.KeyModifiers) && e.Key == Key.W) { Close(); e.Handled = true; }
        else if (Ui.Cmd(e.KeyModifiers) && e.Key == Key.M) { WindowState = WindowState.Minimized; e.Handled = true; }
        else if (Ui.Cmd(e.KeyModifiers) && e.Key == Key.OemComma) { OpenSettings(); e.Handled = true; }
        else if (Ui.Cmd(e.KeyModifiers) && e.Key == Key.Q) { app.Quit(); e.Handled = true; }
    }

#if LOCAL_TESTS
    internal void TestRefresh() => Refresh();
    internal IReadOnlyDictionary<string, ToggleButton> Cards => cards;
    internal ComboBox WindowList => windows;
    internal ComboBox MicList => mics;
    internal bool ScreenNoteShown => screenNote.IsVisible;
    internal bool LostNoteShown => lostNote.IsVisible;
    internal bool MicNoteShown => micNote.IsVisible;
    internal string TabText => (string)tabRec.Content;
    internal string StatusText => status.Text;
    internal bool StatusShown => status.IsVisible;
    internal ToggleButton TabRecord => tabRec;
    internal ToggleButton TabSettings => tabSet;
    internal ToggleButton Pin => pin;
    internal ToggleSwitch Remember => remember;
    internal Button RecordButton => recBtn;
    internal bool SettingsShown => pageSet.IsVisible;
#endif
}
