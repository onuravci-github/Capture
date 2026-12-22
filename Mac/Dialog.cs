using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Capture;

/// <summary>The answer to a question: the action, nothing (Esc, Cancel) or the third button, alone at the left.</summary>
enum Answer { No, Yes, Other }

/// <summary>Simple dark message/confirmation window.</summary>
static class Dialog
{
#if LOCAL_TESTS
    /// <summary>Tests only: answer without showing anything.</summary>
    internal static Func<string, string, bool> TestAnswer;
    internal static Func<string, Answer> TestChoice;
#endif

    /// <param name="danger">The action can't be undone: red, and Return does nothing.</param>
    public static async Task<bool> Show(Window owner, string title, string text, string ok = null, string cancel = null, bool danger = false)
    {
#if LOCAL_TESTS
        if (TestAnswer != null) return TestAnswer(title, text);
#endif
        return await Ask(owner, Make(title, text, ok, cancel, out var result, danger), result) == Answer.Yes;
    }

    /// <summary>Three choices: `other` stands alone at the left ("Don't Save").</summary>
    public static async Task<Answer> Choose(Window owner, string title, string text, string ok, string cancel, string other)
    {
#if LOCAL_TESTS
        if (TestChoice != null) return TestChoice(title);
#endif
        return await Ask(owner, Make(title, text, ok, cancel, out var result, false, other), result);
    }

    static async Task<Answer> Ask(Window owner, Window w, Func<Answer> result)
    {
        if (owner is { IsVisible: true }) { w.WindowStartupLocation = WindowStartupLocation.CenterOwner; await w.ShowDialog(owner); }
        else { var done = new TaskCompletionSource(); w.Closed += (_, _) => done.TrySetResult(); MacNative.Show(w, MacNative.LevelStatus); w.Activate(); await done.Task; }
        return result();
    }

    internal static Window Make(string title, string text, string ok, string cancel, out Func<Answer> result, bool danger = false, string other = null)
    {
        const double wide = 420;
        var answer = Answer.No;
        var w = new Window
        {
            Title = title, Width = wide, CanResize = false, CanMinimize = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ExtendClientAreaToDecorationsHint = true, WindowDecorations = WindowDecorations.BorderOnly, Topmost = true,
        };
        Button Add(string label, Answer a, string kind) { var b = Ui.Button(null, label, () => { answer = a; w.Close(); }, kind); b.MinWidth = 84; return b; }
        var right = Ui.Row(8); right.HorizontalAlignment = HorizontalAlignment.Right;
        if (cancel != null) right.Children.Add(Add(cancel, Answer.No, ""));
        right.Children.Add(Add(ok ?? Loc.T("common.ok"), Answer.Yes, danger ? "danger" : "accent"));
        var bar = new Panel { Margin = new Thickness(0, 18, 0, 0), Children = { right } };
        if (other != null) { var b = Add(other, Answer.Other, ""); b.HorizontalAlignment = HorizontalAlignment.Left; bar.Children.Add(b); }
        var root = Ui.Col(0, Ui.Text(title, 15, weight: FontWeight.SemiBold, margin: new Thickness(0, 0, 0, 8), wrap: true), Ui.Text(text, 13, "TextDim", wrap: true), bar);
        root.Margin = new Thickness(20, 18, 20, 16);
        w.Content = root;
        // SizeToContent is unreliable for such windows: measure the height, and again with the real styles
        void Fit() { foreach (var x in root.GetVisualDescendants().OfType<Layoutable>()) x.InvalidateMeasure(); root.InvalidateMeasure(); root.Measure(new Size(wide, double.PositiveInfinity)); w.Height = Math.Ceiling(root.DesiredSize.Height); }
        Fit(); w.Opened += (_, _) => Fit();
        w.PointerPressed += (_, e) => { if (e.GetCurrentPoint(w).Properties.IsLeftButtonPressed) w.BeginMoveDrag(e); };
        // Return presses the action, whatever has the focus; never one that can't be undone
        w.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape || Ui.Cmd(e.KeyModifiers) && e.Key == Key.W) { e.Handled = true; w.Close(); }
            else if (e.Key == Key.Enter) { e.Handled = true; if (danger) return; answer = Answer.Yes; w.Close(); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        result = () => answer;
        return w;
    }
}
