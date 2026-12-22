using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Capture;

/// <summary>Simple dark message/confirmation window.</summary>
static class Dialog
{
#if LOCAL_TESTS
    /// <summary>Tests only: answer without showing anything.</summary>
    internal static Func<string, string, bool> TestAnswer;
#endif

    public static async Task<bool> Show(Window owner, string title, string text, string ok = null, string cancel = null)
    {
#if LOCAL_TESTS
        if (TestAnswer != null) return TestAnswer(title, text);
#endif
        var w = Make(title, text, ok, cancel, out var result);
        if (owner is { IsVisible: true }) { w.WindowStartupLocation = WindowStartupLocation.CenterOwner; await w.ShowDialog(owner); }
        else { var done = new TaskCompletionSource(); w.Closed += (_, _) => done.TrySetResult(); MacNative.Show(w, MacNative.LevelStatus); w.Activate(); await done.Task; }
        return result();
    }

    internal static Window Make(string title, string text, string ok, string cancel, out Func<bool> result)
    {
        bool yes = false;
        var w = new Window
        {
            Title = title, Width = 400, CanResize = false, CanMinimize = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ExtendClientAreaToDecorationsHint = true, WindowDecorations = WindowDecorations.BorderOnly, Topmost = true,
        };
        var bar = Ui.Row(8); bar.HorizontalAlignment = HorizontalAlignment.Right; bar.Margin = new Thickness(0, 18, 0, 0);
        if (cancel != null) { var c = Ui.Button(null, cancel, w.Close); c.MinWidth = 84; bar.Children.Add(c); }
        var o = Ui.Button(null, ok ?? Loc.T("common.ok"), () => { yes = true; w.Close(); }, "accent"); o.MinWidth = 84; bar.Children.Add(o);
        var root = Ui.Col(0, Ui.Text(title, 14, weight: FontWeight.SemiBold, margin: new Thickness(0, 0, 0, 8), wrap: true), Ui.Text(text, 12.5, "TextDim", wrap: true), bar);
        root.Margin = new Thickness(20, 18, 20, 16);
        w.Content = root;
        // SizeToContent is unreliable for such windows: measure the height
        root.Measure(new Size(400, double.PositiveInfinity)); w.Height = Math.Ceiling(root.DesiredSize.Height);
        w.PointerPressed += (_, e) => { if (e.GetCurrentPoint(w).Properties.IsLeftButtonPressed) w.BeginMoveDrag(e); };
        w.KeyDown += (_, e) => { if (e.Key == Key.Escape) w.Close(); else if (e.Key is Key.Enter or Key.Return) { yes = true; w.Close(); } };
        result = () => yes;
        return w;
    }
}
