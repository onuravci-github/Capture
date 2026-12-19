using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Capture;

/// <summary>The app icon (app.ico, from the Creaps icon family) for windows, the tray and in-app logos.</summary>
static class AppIcon
{
    static ImageSource logo, window;
    static BitmapDecoder ico;

    /// <summary>Large artwork for in-app logos (WPF scales it down smoothly).</summary>
    public static ImageSource Logo => logo ??= Load("pack://application:,,,/Assets/Capture-512.png", 96);

    /// <summary>Window icon (Windows picks the right frame from the .ico).</summary>
    public static ImageSource Window => window ??= BitmapFrame.Create(new Uri("pack://application:,,,/app.ico"));

    /// <summary>The .ico frame closest to (and not smaller than) the given size.</summary>
    public static BitmapSource Frame(int size)
    {
        ico ??= BitmapDecoder.Create(new Uri("pack://application:,,,/app.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var frames = ico.Frames.OrderBy(f => f.PixelWidth).ToList();
        return frames.FirstOrDefault(f => f.PixelWidth >= size) ?? frames.Last();
    }

    static ImageSource Load(string uri, int px)
    {
        var b = new BitmapImage();
        b.BeginInit(); b.UriSource = new Uri(uri); b.DecodePixelWidth = px; b.CacheOption = BitmapCacheOption.OnLoad; b.EndInit(); b.Freeze();
        return b;
    }
}
