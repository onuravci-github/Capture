using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shell;

namespace Capture;

/// <summary>Simple dark message/confirmation window.</summary>
static class Dialog
{
    public static bool Show(Window owner, string title, string text, string ok = null, string cancel = null)
    {
        if (App.Offscreen) { Log.Write($"Dialog: {title} | {text}"); return ok == null; } // self-tests: no window on the user's screen
        var app = Application.Current;
        var w = new Window
        {
            Title = title, Width = 380, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            Style = (Style)app.FindResource("ShellWindow"), Topmost = true,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        if (owner != null && owner.IsVisible) w.Owner = owner;
        bool result = false;
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        root.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        root.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = (Brush)app.FindResource("TextDim") });
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        if (cancel != null)
        {
            var c = new Button { Content = cancel, MinWidth = 84, Margin = new Thickness(0, 0, 8, 0) };
            c.Click += (_, _) => w.Close();
            bar.Children.Add(c);
        }
        var o = new Button { Content = ok ?? Loc.T("common.ok"), MinWidth = 84, Style = (Style)app.FindResource("AccentButton") };
        o.Click += (_, _) => { result = true; w.Close(); };
        bar.Children.Add(o);
        root.Children.Add(bar);
        w.Content = root;
        WindowChrome.SetWindowChrome(w, new WindowChrome { CaptionHeight = 30, GlassFrameThickness = new Thickness(0), ResizeBorderThickness = new Thickness(0) });
        w.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) w.Close(); if (e.Key == System.Windows.Input.Key.Enter) { result = true; w.Close(); } };
        w.ShowDialog();
        return result;
    }
}
