using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Capture;

/// <summary>The title bar of Capture's own windows: 52 points, the Mac's window buttons, the logo and the controls on one line.</summary>
static class TitleBar
{
    public const double Height = 52;
    const double ButtonsLeft = 20, ContentLeft = 92;

    /// <summary>content: the left part of the bar; it moves to the edge in full screen, where the window buttons are gone.</summary>
    public static void Attach(Window w, Control content)
    {
        w.ExtendClientAreaToDecorationsHint = true; w.ExtendClientAreaTitleBarHeightHint = Height;
        void Margin() { var m = content.Margin; content.Margin = new Thickness(OperatingSystem.IsMacOS() && w.WindowState != WindowState.FullScreen ? ContentLeft : 16, m.Top, m.Right, m.Bottom); }
        void Now() { if (w.IsVisible && w.WindowState != WindowState.FullScreen && w.TryGetPlatformHandle() is { HandleDescriptor: "NSWindow" } h) MacNative.CenterWindowButtons(h.Handle, Height, ButtonsLeft); }
        void Place()
        {
            if (!OperatingSystem.IsMacOS()) return;
            try { Now(); Dispatcher.UIThread.Post(Now, DispatcherPriority.Background); }   // once more after macOS has laid out its part
            catch (Exception e) { Log.Write("window buttons: " + e.Message); }
        }
        Margin();
        w.Opened += (_, _) => Place(); w.SizeChanged += (_, _) => Place(); w.Activated += (_, _) => Place(); w.Deactivated += (_, _) => Place();
        w.PropertyChanged += (_, e) => { if (e.Property != Window.WindowStateProperty) return; Margin(); Place(); DispatcherTimer.RunOnce(Place, TimeSpan.FromSeconds(1.2)); };   // again after the full-screen animation
    }

    /// <summary>Logo, name and what belongs to it.</summary>
    public static Control Brand(string name, params Control[] more) => Ui.Row(10, [new Image { Source = App.Logo, Width = 24, Height = 24 }, Ui.Text(name, 14, weight: FontWeight.SemiBold), .. more]);

    /// <summary>An open drop-down list gets Esc and the arrow keys before the window does.</summary>
    public static bool ListOpen(Window w) => w.GetVisualDescendants().OfType<ComboBox>().Any(c => c.IsDropDownOpen);
}
