using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Capture;

/// <summary>
/// Line icons drawn by the app itself (24×24 grid). The shared code names icons by the Windows icon font's character codes;
/// that font may not be shipped with a Mac app, so the same codes are drawn here.
/// </summary>
public sealed class GlyphIcon : Control
{
    public static readonly StyledProperty<string> GlyphProperty = AvaloniaProperty.Register<GlyphIcon, string>(nameof(Glyph));
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<GlyphIcon, double>(nameof(Size), 16);
    public static readonly StyledProperty<IBrush> BrushProperty = AvaloniaProperty.Register<GlyphIcon, IBrush>(nameof(Brush));

    public string Glyph { get => GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    /// <summary>Null: the text colour around it.</summary>
    public IBrush Brush { get => GetValue(BrushProperty); set => SetValue(BrushProperty, value); }

    static GlyphIcon()
    {
        AffectsRender<GlyphIcon>(GlyphProperty, BrushProperty, TextElement.ForegroundProperty);
        AffectsMeasure<GlyphIcon>(SizeProperty);
    }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext dc)
    {
        if (string.IsNullOrEmpty(Glyph)) return;
        var geo = Geo(Glyph);
        var brush = Brush ?? TextElement.GetForeground(this) ?? Brushes.White;
        double s = Size / 24, x = (Bounds.Width - Size) / 2, y = (Bounds.Height - Size) / 2;
        using (dc.PushTransform(Matrix.CreateScale(s, s) * Matrix.CreateTranslation(x, y)))
            dc.DrawGeometry(null, new Pen(brush, Size <= 11 ? 2.6 : Size >= 28 ? 1.4 : 1.8, null, PenLineCap.Round, PenLineJoin.Round), geo);
    }

    static readonly Dictionary<string, Geometry> Cache = new();
    static Geometry Geo(string glyph)
    {
        if (Cache.TryGetValue(glyph, out var g)) return g;
        if (!Paths.TryGetValue(glyph, out var p)) p = Paths["\uE7C3"];
        return Cache[glyph] = Geometry.Parse(p);
    }

    public static bool Known(string glyph) => Paths.ContainsKey(glyph);

    const string Circle = "M21,12 A9,9 0 1 1 3,12 A9,9 0 1 1 21,12";

    static readonly Dictionary<string, string> Paths = new()
    {
        ["\uE7C3"] = "M14,3 H6 A2,2 0 0 0 4,5 V19 A2,2 0 0 0 6,21 H18 A2,2 0 0 0 20,19 V9 Z M14,3 V9 H20",                                   // file
        ["\uE8D6"] = "M9,18 V6 L20,4 V16 M9,18 A3,3 0 1 1 3,18 A3,3 0 1 1 9,18 M20,16 A3,3 0 1 1 14,16 A3,3 0 1 1 20,16",                     // music
        ["\uE70D"] = "M5,9 L12,16 L19,9",                                                                                                       // chevron down
        ["\uE711"] = "M5,5 L19,19 M19,5 L5,19",                                                                                                 // close
        ["\uE73E"] = "M4,12.5 L9.5,18 L20,6.5",                                                                                                 // check
        ["\uE710"] = "M12,5 V19 M5,12 H19",                                                                                                     // add
        ["\uE713"] = "M15,12 A3,3 0 1 1 9,12 A3,3 0 1 1 15,12 M12,2.5 V5 M12,19 V21.5 M2.5,12 H5 M19,12 H21.5 M5.3,5.3 L7,7 M17,17 L18.7,18.7 M18.7,5.3 L17,7 M7,17 L5.3,18.7 M19,12 A7,7 0 1 1 5,12 A7,7 0 1 1 19,12", // settings
        ["\uE946"] = Circle + " M12,11 V16.5 M12,7.6 H12.1",                                                                                     // info
        ["\uE72C"] = "M20,5 V10 H15 M4,19 V14 H9 M5.2,9.5 A7.5,7.5 0 0 1 18.5,7.5 L20,10 M18.8,14.5 A7.5,7.5 0 0 1 5.5,16.5 L4,14",             // refresh
        ["\uE8E5"] = "M14,4 H20 V10 M20,4 L11,13 M18,14 V18 A2,2 0 0 1 16,20 H6 A2,2 0 0 1 4,18 V8 A2,2 0 0 1 6,6 H10",                          // open
        ["\uE74D"] = "M4,6.5 H20 M9,6.5 V4 H15 V6.5 M6,6.5 L7,20 H17 L18,6.5 M10,10.5 V16 M14,10.5 V16",                                         // trash
        ["\uE8C8"] = "M9,9 H20 V20 H9 Z M15,9 V4 H4 V15 H9",                                                                                     // copy
        ["\uE72E"] = "M6,11 H18 V20 H6 Z M8,11 V8 A4,4 0 0 1 16,8 V11",                                                                          // lock
        ["\uE7E8"] = "M12,3 V12 M7,6.2 A8,8 0 1 0 17,6.2",                                                                                       // power
        ["\uE783"] = Circle + " M12,7.5 V13 M12,16.3 H12.1",                                                                                     // error
        ["\uE7BA"] = "M12,4 L21.5,20 H2.5 Z M12,10 V14.5 M12,17.3 H12.1",                                                                        // warning
        ["\uE896"] = "M12,4 V15 M7,10.5 L12,15.5 L17,10.5 M5,20 H19",                                                                            // download
        ["\uE715"] = "M4,6 H20 V18 H4 Z M4,7 L12,13 L20,7",                                                                                      // mail
        // --- Capture ---
        ["\uE740"] = "M14,4 H20 V10 M20,4 L13,11 M10,20 H4 V14 M4,20 L11,13",                                                                       // all screens
        ["\uE7F4"] = "M4,4 H20 A1.5,1.5 0 0 1 21.5,5.5 V15 A1.5,1.5 0 0 1 20,16.5 H4 A1.5,1.5 0 0 1 2.5,15 V5.5 A1.5,1.5 0 0 1 4,4 Z M12,16.5 V20.5 M7.5,20.5 H16.5", // screen
        ["\uE923"] = "M8,8 V4 H20 V16 H16 M4,8 H16 V20 H4 Z",                                                                                      // window
        ["\uE7A8"] = "M7,2 V17 H22 M2,7 H17 V22",                                                                                                  // area
        ["\uE720"] = "M12,3 A3,3 0 0 1 15,6 V11 A3,3 0 0 1 9,11 V6 A3,3 0 0 1 12,3 Z M5.5,11 A6.5,6.5 0 0 0 18.5,11 M12,17.5 V21 M8.5,21 H15.5",       // microphone
        ["\uE767"] = "M3.5,9.5 V14.5 H7 L12,19 V5 L7,9.5 Z M15.5,9 A4.5,4.5 0 0 1 15.5,15 M18,6 A8.5,8.5 0 0 1 18,18",                                  // speaker
        ["\uE722"] = "M4,7.5 H7.5 L9.5,4.5 H14.5 L16.5,7.5 H20 A1.5,1.5 0 0 1 21.5,9 V18 A1.5,1.5 0 0 1 20,19.5 H4 A1.5,1.5 0 0 1 2.5,18 V9 A1.5,1.5 0 0 1 4,7.5 Z M15.8,13 A3.8,3.8 0 1 1 8.2,13 A3.8,3.8 0 1 1 15.8,13", // camera
        ["\uE70F"] = "M4,20 L5,15.5 L16.5,4 L20,7.5 L8.5,19 Z M14,6.5 L17.5,10",                                                                      // edit
        ["\uE768"] = "M7,4 L20,12 L7,20 Z",                                                                                                        // play
        ["\uE769"] = "M8,4 V20 M16,4 V20",                                                                                                         // pause
        ["\uE74E"] = "M4,4 H17 L20,7 V20 H4 Z M8,4 V9 H15 V4 M7,20 V13 H17 V20",                                                                     // save
        ["\uE792"] = "M11,20 H4 V4 H17 L20,7 V11 M8,4 V9 H15 V4 M13,20 L13.6,17.4 L19.5,11.5 L21.5,13.5 L15.6,19.4 Z",                                 // save as
        ["\uE7A7"] = "M4,9 H14 A5.5,5.5 0 0 1 14,20 H9 M8.5,4.5 L4,9 L8.5,13.5",                                                                     // undo
        ["\uE7A6"] = "M20,9 H10 A5.5,5.5 0 0 0 10,20 H15 M15.5,4.5 L20,9 L15.5,13.5",                                                                // redo
        ["\uED25"] = "M4,19 L6.5,11 H22 L19.5,19 Z M4,19 A2,2 0 0 1 3,17 V6 A2,2 0 0 1 5,4 H9 L11,7 H18 A2,2 0 0 1 20,9 V11",                          // open folder
        ["\uE8C6"] = "M9,6.5 A2.8,2.8 0 1 1 3.4,6.5 A2.8,2.8 0 1 1 9,6.5 M9,17.5 A2.8,2.8 0 1 1 3.4,17.5 A2.8,2.8 0 1 1 9,17.5 M8.6,8.2 L20.5,17 M8.6,15.8 L20.5,7", // cut
        ["\uE718"] = "M9,3 H15 L14.3,9.5 L17.5,13 H6.5 L9.7,9.5 Z M12,13 V21",                                                                       // pin
        ["\uE71D"] = "M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z",                                                   // apps
        ["\uE823"] = Circle + " M12,7 V12.5 L15.5,14.5",                                                                                          // later
    };
}
