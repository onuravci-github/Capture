using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Capture;

/// <summary>Line height for a font size (texts that set their own keep it).</summary>
public sealed class LineRoom : Avalonia.Data.Converters.IValueConverter
{
    public static readonly LineRoom I = new();
    public object Convert(object v, Type t, object p, System.Globalization.CultureInfo c) => v is double size ? Math.Round(size * 1.38) : double.NaN;
    public object ConvertBack(object v, Type t, object p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Small building blocks for the Mac screens.</summary>
public static class Ui
{
    public static IBrush Res(string key) => Application.Current.TryGetResource(key, null, out var v) && v is IBrush b ? b : Brushes.White;

    public static TextBlock Text(string text, double size = 13, string color = "Text", FontWeight weight = default, Thickness margin = default, bool wrap = false) => new()
    {
        Text = text, FontSize = size, Foreground = Res(color), FontWeight = weight == default ? FontWeight.Normal : weight, Margin = margin,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
    };

    public static GlyphIcon Icon(string glyph, double size = 15, string color = null) => new()
    { Glyph = glyph, Size = size, Brush = color == null ? null : Res(color), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };

    /// <summary>"/Users/name/Movies" → "~/Movies", as Mac people write it.</summary>
    public static string Home(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 1 && path != null && (path == home || path.StartsWith(home + System.IO.Path.DirectorySeparatorChar)) ? "~" + path[home.Length..].Replace('\\', '/') : path;
    }

    public static StackPanel Row(double spacing, params Control[] children)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        p.Children.AddRange(children); return p;
    }

    public static StackPanel Col(double spacing, params Control[] children)
    {
        var p = new StackPanel { Spacing = spacing };
        p.Children.AddRange(children); return p;
    }

    /// <summary>A label that takes its colour from the button around it.</summary>
    static TextBlock Plain(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>kind: "", "accent", "danger", "ghost", "icon".</summary>
    public static Button Button(string glyph, string text, Action click, string kind = "", string tip = null, string glyphColor = null)
    {
        var b = new Button();
        if (kind.Length > 0) b.Classes.Add(kind);
        b.Content = text == null ? Icon(glyph, 16, glyphColor) : glyph == null ? Plain(text) : Row(8, Icon(glyph, 14, glyphColor), Plain(text));
        if (tip != null) ToolTip.SetTip(b, tip);
        if (click != null) b.Click += (_, _) => click();
        return b;
    }

    public static ToggleButton Chip(string glyph, string text, object tag = null, string kind = null)
    {
        var t = new ToggleButton { Tag = tag, Content = glyph == null ? Plain(text) : Row(6, Icon(glyph, 13), Plain(text)) };
        if (kind != null) t.Classes.Add(kind);
        return t;
    }

    /// <summary>Makes chips single-choice. Returns a function that tells the chosen tag.</summary>
    public static Func<object> OneOf(IReadOnlyList<ToggleButton> chips, object initial, Action changed)
    {
        object cur = initial;
        foreach (var c in chips)
        {
            c.IsChecked = Equals(c.Tag, initial);
            c.Click += (_, _) =>
            {
                bool same = Equals(cur, c.Tag);
                cur = c.Tag;
                foreach (var o in chips) o.IsChecked = Equals(o.Tag, cur);
                if (!same) changed?.Invoke();
            };
        }
        return () => cur;
    }

    public static Grid Grid(string cols, string rows, params (Control c, int col, int row)[] items)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions(cols), RowDefinitions = new RowDefinitions(rows) };
        foreach (var (c, col, row) in items) { Avalonia.Controls.Grid.SetColumn(c, col); Avalonia.Controls.Grid.SetRow(c, row); g.Children.Add(c); }
        return g;
    }

    public static Border Card(Control child, Thickness padding = default, double radius = 10, string bg = "Bg1") => new()
    { Background = Res(bg), CornerRadius = new CornerRadius(radius), Padding = padding, Child = child, ClipToBounds = true };

    public static Border Divider(double margin = 8) => new() { Width = 1, Height = 20, Background = Res("Line"), Margin = new Thickness(margin, 0), VerticalAlignment = VerticalAlignment.Center };

    public static T Tip<T>(T c, string tip) where T : Control { ToolTip.SetTip(c, tip); return c; }

    /// <summary>⌘ on a Mac; Ctrl in the development preview on other systems.</summary>
    public static bool Cmd(KeyModifiers m) => (m & (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)) != 0;
    public static KeyModifiers CmdKey => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    public static MenuItem Menu(string text, string glyph, Action act, KeyGesture gesture = null)
    {
        var m = new MenuItem { Header = text, Icon = Icon(glyph, 14), InputGesture = gesture };
        m.Click += (_, _) => act();
        return m;
    }

    /// <summary>A round icon, a title and a text in the middle of an empty area.</summary>
    public static StackPanel Empty(string glyph, string title, string text)
    {
        var p = Col(8, new Border { Width = 60, Height = 60, CornerRadius = new CornerRadius(30), Background = Res("AccentSoft"), HorizontalAlignment = HorizontalAlignment.Center, Child = Icon(glyph, 26, "AccentHover"), Margin = new Thickness(0, 0, 0, 8) },
            Text(title, 16, weight: FontWeight.SemiBold), Text(text, 13, "TextDim", wrap: true));
        p.MaxWidth = 520; p.HorizontalAlignment = HorizontalAlignment.Center; p.VerticalAlignment = VerticalAlignment.Center;
        foreach (var t in p.Children.OfType<TextBlock>()) { t.HorizontalAlignment = HorizontalAlignment.Center; t.TextAlignment = TextAlignment.Center; }
        return p;
    }
}
