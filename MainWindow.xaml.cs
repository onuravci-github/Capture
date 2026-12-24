using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NAudio.CoreAudioApi;

namespace Capture;

public record DeviceItem(string Id, string Name) { public override string ToString() => Name; }

public partial class MainWindow : Window
{
    readonly App app = App.Me;
    Settings S => app.S;
    bool loading = true;

    public MainWindow()
    {
        InitializeComponent();
        Logo.Source = AppIcon.Logo;
        Icon = AppIcon.Window;
        LoadState();
        loading = false;
        app.StateChanged += UpdateState;
        HubLink.Changed += RefreshHub;
        Closed += (_, _) => { app.StateChanged -= UpdateState; HubLink.Changed -= RefreshHub; };
        UpdateState();
        Loaded += (_, _) => PlaceBottomRight();
        Deactivated += (_, _) => { if (capturing != null) Hotkey_LostFocus(capturing, null); };
    }

    /// <summary>Screen the window opens on: the screen under the mouse cursor when it opens.</summary>
    public Native.MonitorInfo Home;

    public void PlaceBottomRight()
    {
        if (App.Offscreen) { Left = -20000; Top = 0; return; }
        var m = Home ??= Native.MonitorUnderCursor();
        // Never taller than the screen: the settings page scrolls instead
        var dpi0 = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        MaxHeight = Math.Max(300, (m.Work.H - 32 * dpi0.DpiScaleY) / dpi0.DpiScaleY);
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        int w = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX), h = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY), pad = (int)(16 * dpi.DpiScaleX);
        Native.MoveWindowTo(this, m.Work.Right - w - pad, m.Work.Bottom - h - pad);
    }

    public void OpenSettings() => TabSet.IsChecked = true;

    /// <summary>Settings tab, scrolled to the Creaps row (tray: "Creaps Hub" when the Hub is not installed yet).</summary>
    public void ShowCreaps()
    {
        OpenSettings();
        Dispatcher.BeginInvoke(() => CreapsSection.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    void LoadState()
    {
        // Source
        var mons = Native.ListMonitors();
        ScreenCombo.ItemsSource = mons;
        ScreenCombo.SelectedItem = mons.FirstOrDefault(m => m.Device == S.ScreenDevice) ?? mons.FirstOrDefault(m => m.Primary) ?? mons.FirstOrDefault();
        RefreshWindows();
        ShowSource();
        UpdateRegionText();

        // Audio
        var mics = new List<DeviceItem> { new("", Loc.T("main.defaultMic")) };
        mics.AddRange(AudioRec.ListDevices(DataFlow.Capture).Select(d => new DeviceItem(d.id, d.name)));
        MicCombo.ItemsSource = mics;
        MicCombo.SelectedItem = mics.FirstOrDefault(d => d.Id == S.MicDevice) ?? mics[0];
        var outs = new List<DeviceItem> { new("", Loc.T("main.defaultOut")) };
        outs.AddRange(AudioRec.ListDevices(DataFlow.Render).Select(d => new DeviceItem(d.id, d.name)));
        SysCombo.ItemsSource = outs;
        SysCombo.SelectedItem = outs.FirstOrDefault(d => d.Id == S.SysDevice) ?? outs[0];
        MicOn.IsChecked = S.Mic; SysOn.IsChecked = S.SysAudio;
        MicCombo.IsEnabled = S.Mic; SysCombo.IsEnabled = S.SysAudio;

        // Video
        Fps30.IsChecked = S.Fps != 60; Fps60.IsChecked = S.Fps == 60;
        MouseOn.IsChecked = S.DrawMouse;

        // Settings
        HkToggle.Text = S.HotkeyToggle; HkAudio.Text = S.HotkeyAudio; HkShow.Text = S.HotkeyShow; HkShot.Text = S.HotkeyShot;
        AutoStart.IsChecked = Native.GetAutoStart();
        Indicator.IsChecked = S.ShowIndicator;
        CountdownOn.IsChecked = S.CountdownOn;
        RememberOn.IsChecked = S.RememberChoices;
        NotifyOn.IsChecked = S.Notifications;
        UpdatesSection.Visibility = Updater.ShowSection ? Visibility.Visible : Visibility.Collapsed;
        VersionText.Text = Loc.F("main.version", Updater.Version);
        AutoUpdateOn.IsChecked = S.CheckForUpdatesAutomatically;
        CoffeeBtn.Visibility = HubLink.CoffeeVisible ? Visibility.Visible : Visibility.Collapsed;
        RefreshHub();
        // "Record HDR" only makes sense on an HDR display
        HdrOn.IsChecked = S.RecordHdr;
        HdrOn.Visibility = HdrDisplay.AnyHdr() ? Visibility.Visible : Visibility.Collapsed;
        TopmostOn.IsChecked = PinBtn.IsChecked = S.AlwaysOnTop;
        Topmost = S.AlwaysOnTop;
        foreach (ComboBoxItem it in EncCombo.Items) if ((string)it.Tag == S.Encoder) EncCombo.SelectedItem = it;
        if (EncCombo.SelectedItem == null) EncCombo.SelectedIndex = 0;
        OutDir.Text = S.OutputDir;
        foreach (ComboBoxItem it in LangCombo.Items)
        {
            it.Content = Loc.LanguageName((string)it.Tag); // each language's own name, from its file
            if ((string)it.Tag == Loc.Lang) LangCombo.SelectedItem = it;
        }
        ShowHotkeyErrors();
    }

    /// <summary>The card of the current source. It also changes by itself: back to "Screen" once a recording has started.</summary>
    void ShowSource()
    {
        var card = S.Source switch { "all" => SrcAll, "window" => SrcWindow, "region" => SrcRegion, "audio" => SrcAudio, _ => SrcScreen };
        if (card.IsChecked == true) return;
        bool was = loading; loading = true;
        card.IsChecked = true;
        loading = was;
        if (!loading) Dispatcher.BeginInvoke(PlaceBottomRight, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    void RefreshWindows()
    {
        var prev = (WindowCombo.SelectedItem as Native.WinInfo)?.Hwnd ?? app.SelectedWindow;
        var wins = Native.ListWindows();
        WindowCombo.ItemsSource = wins;
        WindowCombo.SelectedItem = wins.FirstOrDefault(w => w.Hwnd == prev) ?? wins.FirstOrDefault();
    }

    public void UpdateState()
    {
        bool rec = app.Session != null;
        RecText.Text = Loc.T(app.Busy ? "main.preparing" : rec ? "main.stop" : "main.start");
        RecDot.CornerRadius = new CornerRadius(rec ? 2 : 6);
        RecBtn.IsEnabled = !app.Busy;
        ShotBtn.IsEnabled = !app.Busy && !rec;
        ShotBtn.ToolTip = Loc.T("main.shotTip") + (string.IsNullOrEmpty(S.HotkeyShot) ? "" : "  ·  " + S.HotkeyShot);
        RecKey.Text = S.HotkeyToggle;
        Status.Text = app.LastMessage ?? "";
        ShowSource();
        UpdateRegionText();
    }

    void UpdateRegionText()
    {
        RegionText.Text = app.SavedRegion is { } r
            ? Loc.F("main.regionInfo", r.W, r.H, r.Left, r.Top)
            : Loc.T("main.regionNone");
        RegionText.Foreground = (System.Windows.Media.Brush)FindResource(app.SavedRegion != null ? "Text" : "TextDim");
    }

    async Task PickRegionNow()
    {
        if (app.Busy || app.Session != null) return;
        await app.PickRegion();
        UpdateRegionText();
    }

    // Clicking the "Region" card opens the selector directly (also when it is already selected)
    async void SrcRegion_Click(object s, RoutedEventArgs e) { if (!loading) await PickRegionNow(); }
    async void RegionBox_Click(object s, MouseButtonEventArgs e) => await PickRegionNow();

    async void Shot_Click(object s, RoutedEventArgs e) => await app.TakeScreenshot();

    void ApplyTopmost(bool on)
    {
        S.AlwaysOnTop = on; S.Save();
        Topmost = on;
        loading = true;
        PinBtn.IsChecked = TopmostOn.IsChecked = on;
        loading = false;
    }

    void Pin_Click(object s, RoutedEventArgs e) => ApplyTopmost(PinBtn.IsChecked == true);
    void Topmost_Changed(object s, RoutedEventArgs e) { if (!loading) ApplyTopmost(TopmostOn.IsChecked == true); }
    void Hdr_Changed(object s, RoutedEventArgs e) { if (!loading) { S.RecordHdr = HdrOn.IsChecked == true; S.Save(); } }

    void AutoUpdate_Changed(object s, RoutedEventArgs e) { if (!loading) { S.CheckForUpdatesAutomatically = AutoUpdateOn.IsChecked == true; S.Save(); } }

    async void CheckUpdates_Click(object s, RoutedEventArgs e)
    {
        CheckUpdatesBtn.IsEnabled = false;
        UpdateStatus.Text = Loc.T("update.checking"); UpdateStatus.Visibility = Visibility.Visible;
        try { UpdateStatus.Text = await Updater.CheckNowAsync(); }
        catch (Exception ex) { Log.Write("Update check: " + ex.Message); UpdateStatus.Text = Loc.T("update.failed"); }
        finally { CheckUpdatesBtn.IsEnabled = true; }
    }

    void Notify_Changed(object s, RoutedEventArgs e) { if (!loading) { S.Notifications = NotifyOn.IsChecked == true; S.Save(); if (!S.Notifications) ShotToast.CloseAll(); } }
    void Countdown_Changed(object s, RoutedEventArgs e) { if (!loading) { S.CountdownOn = CountdownOn.IsChecked == true; S.Save(); } }

    void Remember_Changed(object s, RoutedEventArgs e)
    {
        if (loading) return;
        S.RememberChoices = RememberOn.IsChecked == true;
        if (!S.RememberChoices) S.ForgetChoices();
        S.Save();
        UpdateState();
    }

    // ---------- Events ----------
    void Tab_Checked(object s, RoutedEventArgs e)
    {
        if (PageRec == null) return;
        PageRec.Visibility = TabRec.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSet.Visibility = TabSet.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.BeginInvoke(PlaceBottomRight, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    void Source_Checked(object s, RoutedEventArgs e)
    {
        string src = SrcAll.IsChecked == true ? "all" : SrcWindow.IsChecked == true ? "window" : SrcRegion.IsChecked == true ? "region" : SrcAudio.IsChecked == true ? "audio" : "screen";
        ScreenRow.Visibility = src == "screen" ? Visibility.Visible : Visibility.Collapsed;
        RegionRow.Visibility = src == "region" ? Visibility.Visible : Visibility.Collapsed;
        WindowRow.Visibility = WindowHint.Visibility = src == "window" ? Visibility.Visible : Visibility.Collapsed;
        VideoOpts.Visibility = src == "audio" ? Visibility.Collapsed : Visibility.Visible;
        if (loading) return;
        S.Source = src; S.Save();
        Dispatcher.BeginInvoke(PlaceBottomRight, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    void ScreenCombo_Changed(object s, SelectionChangedEventArgs e)
    {
        if (loading || ScreenCombo.SelectedItem is not Native.MonitorInfo m) return;
        S.ScreenDevice = m.Device; S.Save();
    }

    void WindowCombo_Open(object s, EventArgs e) => RefreshWindows();
    void RefreshWindows_Click(object s, RoutedEventArgs e) => RefreshWindows();

    void Audio_Changed(object s, RoutedEventArgs e)
    {
        if (loading) return;
        S.Mic = MicOn.IsChecked == true; S.SysAudio = SysOn.IsChecked == true;
        MicCombo.IsEnabled = S.Mic; SysCombo.IsEnabled = S.SysAudio;
        S.Save();
    }

    void Device_Changed(object s, SelectionChangedEventArgs e)
    {
        if (loading) return;
        S.MicDevice = (MicCombo.SelectedItem as DeviceItem)?.Id ?? "";
        S.SysDevice = (SysCombo.SelectedItem as DeviceItem)?.Id ?? "";
        S.Save();
    }

    void Fps_Click(object s, RoutedEventArgs e)
    {
        S.Fps = s == Fps60 ? 60 : 30;
        Fps30.IsChecked = S.Fps == 30; Fps60.IsChecked = S.Fps == 60;
        S.Save();
    }

    void Mouse_Changed(object s, RoutedEventArgs e) { if (!loading) { S.DrawMouse = MouseOn.IsChecked == true; S.Save(); } }

    async void Rec_Click(object s, RoutedEventArgs e)
    {
        if (app.Session != null) { await app.StopRecording(); return; }
        CaptureTarget t = null;
        if (S.Source == "window")
        {
            if (WindowCombo.SelectedItem is not Native.WinInfo w) { app.LastMessage = Loc.T("main.pickWindowFirst"); UpdateState(); return; }
            app.SelectedWindow = w.Hwnd;
            t = new CaptureTarget { Kind = SourceKind.Window, Hwnd = w.Hwnd, Title = w.Title };
        }
        // The area is written right above this button: start with it. (The shortcut and the tray show it first and wait for the OK.)
        else if (S.Source == "region" && app.SavedRegion is { } r && Native.VirtualScreen() is var v && r.Left >= v.Left && r.Top >= v.Top && r.Right <= v.Right && r.Bottom <= v.Bottom)
            t = App.RegionTarget(r);
        await app.StartRecording(null, t);
    }

    TextBox capturing; string captureOld;

    void Hotkey_GotFocus(object s, KeyboardFocusChangedEventArgs e)
    {
        var tb = (TextBox)s;
        if (capturing == tb) return;
        capturing = tb; captureOld = tb.Text;
        tb.Text = Loc.T("main.hkPress");
        HkInfo.Text = Loc.T("main.hkCapturing");
        HkInfo.Foreground = (System.Windows.Media.Brush)FindResource("TextFaint");
        app.BeginHotkeyCapture((m, vk) => ApplyHotkey(tb, (ModifierKeys)m, KeyInterop.KeyFromVirtualKey((int)vk)));
    }

    void Hotkey_LostFocus(object s, KeyboardFocusChangedEventArgs e)
    {
        var tb = (TextBox)s;
        if (capturing != tb) return;
        capturing = null;
        if (tb.Text == Loc.T("main.hkPress")) tb.Text = captureOld;
        app.EndHotkeyCapture();
        ShowHotkeyErrors();
    }

    void Hotkey_KeyDown(object s, KeyEventArgs e)
    {
        // Fallback if the hook did not catch it
        e.Handled = true;
        ApplyHotkey((TextBox)s, Keyboard.Modifiers, e.Key == Key.System ? e.SystemKey : e.Key);
    }

    void ApplyHotkey(TextBox tb, ModifierKeys mods, Key key)
    {
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        string val;
        if (key == Key.Escape && mods == ModifierKeys.None) { tb.Text = captureOld; Keyboard.ClearFocus(); return; }
        if (key is Key.Back or Key.Delete && mods == ModifierKeys.None) val = "";
        else
        {
            if (mods == ModifierKeys.None && !(key >= Key.F1 && key <= Key.F24))
            {
                HkInfo.Text = Loc.T("main.hkNeedMod");
                HkInfo.Foreground = (System.Windows.Media.Brush)FindResource("Io");
                return;
            }
            val = Hotkey.Format(mods, key);
        }
        captureOld = val;
        tb.Text = val;
        switch ((string)tb.Tag)
        {
            case "toggle": S.HotkeyToggle = val; break;
            case "audio": S.HotkeyAudio = val; break;
            case "show": S.HotkeyShow = val; break;
            case "shot": S.HotkeyShot = val; break;
        }
        S.Save();
        app.RegisterHotkeys();
        ShowHotkeyErrors();
        UpdateState();
        Keyboard.ClearFocus();
    }

    void ShowHotkeyErrors()
    {
        HkInfo.Text = app.HotkeyErrors.Count == 0
            ? Loc.T("main.hkInfo")
            : Loc.F("main.hkFailed", string.Join(", ", app.HotkeyErrors));
        HkInfo.Foreground = (System.Windows.Media.Brush)FindResource(app.HotkeyErrors.Count == 0 ? "TextFaint" : "Io");
    }

    void AutoStart_Changed(object s, RoutedEventArgs e)
    {
        if (loading) return;
        try { Native.SetAutoStart(AutoStart.IsChecked == true); }
        catch (Exception ex) { app.LastMessage = Loc.F("main.autoStartFailed", ex.Message); UpdateState(); }
    }

    void Indicator_Changed(object s, RoutedEventArgs e) { if (!loading) { S.ShowIndicator = Indicator.IsChecked == true; S.Save(); } }

    void Enc_Changed(object s, SelectionChangedEventArgs e)
    {
        if (loading || EncCombo.SelectedItem is not ComboBoxItem it) return;
        S.Encoder = (string)it.Tag; S.Save();
    }

    void Lang_Changed(object s, SelectionChangedEventArgs e)
    {
        if (loading || LangCombo.SelectedItem is not ComboBoxItem it) return;
        var lang = (string)it.Tag;
        if (lang == Loc.Lang) return;
        // Reopen the window in the new language (open review windows switch once they are closed)
        Dispatcher.BeginInvoke(() => app.ChangeLanguage(lang));
    }

    void PickDir_Click(object s, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFolderDialog { Title = Loc.T("main.folderPick"), InitialDirectory = Directory.Exists(S.OutputDir) ? S.OutputDir : "" };
        if (d.ShowDialog(this) == true) { S.OutputDir = d.FolderName; OutDir.Text = S.OutputDir; S.Save(); }
    }

    void OpenDir_Click(object s, RoutedEventArgs e) => App.OpenFolder(S.OutputDir);

    // ---------- Creaps row ----------
    void RefreshHub()
    {
        bool busy = HubLink.Installing;
        HubBtn.IsEnabled = !busy;
        HubBtn.Content = busy
            ? (HubLink.Progress >= 0 ? Loc.F("creaps.hubInstallingPct", HubLink.Progress * 100) : Loc.T("creaps.hubInstalling"))
            : Loc.T(HubLink.Installed ? "creaps.hubOpen" : "creaps.hubInstall");
        HubStatus.Text = Loc.T(!busy && HubLink.Failed ? "creaps.hubFailed" : "creaps.hubAbout");
        HubStatus.Foreground = (System.Windows.Media.Brush)FindResource(!busy && HubLink.Failed ? "Io" : "TextFaint");
    }

    void Hub_Click(object s, RoutedEventArgs e) { HubLink.OpenOrInstall(); RefreshHub(); }
    void Feedback_Click(object s, RoutedEventArgs e) => HubLink.SendFeedback();
    void Coffee_Click(object s, RoutedEventArgs e) => HubLink.BuyCoffee();

    void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Close_Click(object s, RoutedEventArgs e) => Close();
    void Quit_Click(object s, RoutedEventArgs e) => app.Quit();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        base.OnKeyDown(e);
    }
}
